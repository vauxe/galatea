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

    let requestOwner (pending: PendingRequest) =
        let owner = operationOwner pending.target pending.operation

        match pending.request with
        | Request.Message message -> "message:" + pending.target + ":" + message.id
        | Request.ReadHistory(_, read) ->
            let source =
                match read.view with
                | HistoryReadView.ContentBytes(digest, _) -> [ digest ]
                | HistoryReadView.RecordText(record, entry, field, _) -> [ record; defaultArg entry ""; field ]
                | HistoryReadView.Conversation _ -> []

            owner + ":" + JsonSerializer.Serialize source
        | Request.Execute(_, _, body) ->
            let fields, source =
                match pending.operation, ClientJson.field "source" body with
                | "capture", Some source ->
                    [ "kind"; "id"; "path"; "field"; "base"; "target"; "range_start"; "range_end" ], source
                | "capture", None -> [ "path"; "offset"; "maximum_bytes" ], body
                | _ -> [], body

            if fields.IsEmpty then
                owner
            else
                let identity =
                    fields
                    |> List.map (fun name ->
                        ClientJson.field name source
                        |> Option.map (fun value ->
                            if value.ValueKind = JsonValueKind.String then
                                JsonSerializer.Serialize(value.GetString())
                            else
                                value.GetRawText())
                        |> Option.defaultValue "null")
                    |> JsonSerializer.Serialize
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
                       | Request.Execute(_, RequestOperation.Workspace _, _) -> true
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

    let sendAs target (purpose: PendingPurpose) request state =
        let operation = purpose.operation

        if not state.connected then
            { state with
                feedback = localFeedback operation "Disconnected; reconnect before sending." state },
            []
        else
            let id = Request.id request

            let pending =
                { target = target
                  purpose = purpose
                  request = request
                  current = true }

            let owner = requestOwner pending

            let order =
                match request with
                | Request.Message _ when not (List.contains id state.messageOrder) -> state.messageOrder @ [ id ]
                | _ -> state.messageOrder

            { state with
                messageOrder = order
                pending =
                    state.pending
                    |> Map.map (fun _ previous ->
                        if previous.current && requestOwner previous = owner then
                            { previous with current = false }
                        else
                            previous)
                    |> Map.add id pending },
            [ ClientEffect.Send request ]
