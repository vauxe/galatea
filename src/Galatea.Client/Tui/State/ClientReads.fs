namespace Galatea.Tui

open Galatea.Protocol

/// Retained reads own chunk progression, source validation, and deferred copying.
module internal ClientReads =
    open ClientConversations
    open ClientRequests

    let private textRange offset =
        {
            offset = offset
            maximumBytes = HistoryRange.maxBytes
        }

    let private copySourceField (field: CopyContent) = field.source

    let private pendingCopyField target source field state =
        state.pendingCopy
        |> Option.bind (fun copy ->
            if
                copy.target = target
                && copy.source = source
                && copySourceField copy.field = field
            then
                Some copy.field
            else
                None)

    let loadingOffset target entry field (state: ClientSnapshot) =
        state.pending
        |> Map.values
        |> Seq.tryPick (fun pending ->
            match pending.recordRead with
            | Some read when
                pending.current
                && pending.target = target
                && read.source.entry = entry
                && read.field = field
                ->
                state.recordProgress.TryFind(target, read.source, field)
                |> Option.map _.nextOffset
                |> Option.orElse (Some read.offset)
            | _ -> None)

    let private automatic (pending: PendingRequest) =
        match pending.context with
        | RequestContext.ConversationBody _ -> true
        | _ -> false

    let private loadRecordText body initiatedByUser target (read: RecordRead) state =
        let session = state.conversations[target].session

        let matching =
            state.pending
            |> Map.toSeq
            |> Seq.choose (fun (id, pending) ->
                match pending.recordRead with
                | Some active when
                    pending.target = target
                    && active.source = read.source
                    && active.field = read.field
                    ->
                    Some(id, pending, active.offset)
                | _ -> None)
            |> Seq.toList

        match session with
        | _ when
            matching
            |> List.exists (fun (_, pending, offset) -> pending.current && offset = read.offset)
            ->
            state, []
        | None -> state, []
        | Some session ->
            let read, state =
                if not initiatedByUser || matching.IsEmpty then
                    read, state
                else
                    { read with offset = 0L },
                    { state with
                        pending =
                            (state.pending, matching)
                            ||> List.fold (fun pending (id, request, _) ->
                                pending.Add(id, { request with current = false }))
                        recordProgress = state.recordProgress.Remove(target, read.source, read.field)
                    }

            let id, state = requestId state

            let request =
                Request.ReadHistory(
                    id,
                    {
                        session = session
                        view = HistoryReadView.RecordText(read.source.record, read.field, textRange read.offset)
                    }
                )

            let context =
                if body then
                    RequestContext.ConversationBody read.source.entry
                else
                    RequestContext.RecordText read.source.entry

            if initiatedByUser then
                sendAs target None context request state
            else
                sendBackground target None context request state

    let private copyFieldText (item: ClientItem) field text =
        if field = CopyContent.ShellOutput then
            ClientItem.outputText item text
        else
            Ok text

    let loadText displayId field (state: ClientSnapshot) =
        let target = state.selected
        let view = state.conversations[target]

        match tryItem displayId view |> Option.map (fun item -> item, item.retained) with
        | None -> state, []
        | Some(item, _) when item.fullText.ContainsKey field -> state, []
        | Some(_, Some source) ->
            let offset =
                state.recordProgress.TryFind(target, source, field)
                |> Option.map _.nextOffset
                |> Option.defaultValue 0L

            loadRecordText
                false
                true
                target
                {
                    source = source
                    field = field
                    offset = offset
                }
                state
        | Some(_, None) ->
            { state with
                feedback = localFeedback ClientOperation.RecordText "No saved text is available for this item." state
            },
            []

    let copyItem displayId field (state: ClientSnapshot) =

        let item = tryItem displayId state.conversations[state.selected]
        let sourceField = copySourceField field

        let content =
            item
            |> Option.bind (fun value ->
                value.fullText.TryFind sourceField
                |> Option.orElseWith (fun () ->
                    if
                        (match ClientItem.fieldAvailability sourceField value with
                         | Some ContentAvailability.Chunked
                         | Some ContentAvailability.ReadFailed -> true
                         | _ -> false)
                        || (sourceField = ClientItem.textField value
                            && (value.parts
                                |> List.exists (function
                                    | HistoryPart.Text _ -> false
                                    | _ -> true)))
                    then
                        None
                    elif sourceField = ClientItem.textField value then
                        Some value.text
                    elif sourceField = RecordField.Diff then
                        value.diff |> Option.map _.text
                    elif sourceField = RecordField.Arguments then
                        value.arguments
                    else
                        None))

        match content, item, item |> Option.bind _.retained with
        | Some text, Some source, _ ->
            match copyFieldText source field text with
            | Ok copied -> { state with pendingCopy = None }, [ ClientEffect.Copy(state.selected, copied) ]
            | Error problem ->
                { state with
                    pendingCopy = None
                    feedback = localFeedback ClientOperation.Copy problem state
                },
                []
        | None, _, Some source when state.connected ->
            let loading =
                { state with
                    pendingCopy =
                        Some
                            {
                                target = state.selected
                                source = source
                                field = field
                            }
                    feedback = ClientFeedback.progress "Loading text to copy…" state.feedback
                }

            loadText displayId sourceField loading
        | _ ->
            { state with
                pendingCopy = None
                feedback =
                    localFeedback
                        ClientOperation.Copy
                        (if state.connected then
                             "Full text is unavailable."
                         else
                             "Reconnect to copy the full text.")
                        state
            },
            []

    let private currentItem (pending: PendingRequest) (read: RecordRead) (state: ClientSnapshot) =
        state.conversations.TryFind pending.target
        |> Option.bind (fun view ->
            match pending.request with
            | Request.ReadHistory(_, request) when view.session = Some request.session ->
                tryItem read.source.entry view
                |> Option.filter (fun item -> item.retained = Some read.source)
            | _ -> None)

    let private activeBody (pending: PendingRequest) (state: ClientSnapshot) =
        state.active = ActiveSurface.Session pending.target && pending.current

    let private failedBody pending read state =
        if
            automatic pending
            && activeBody pending state
            && (currentItem pending read state).IsSome
        then
            change
                pending.target
                (mapItem read.source.entry (ClientItem.setFieldAvailability read.field ContentAvailability.ReadFailed))
                state
        else
            state

    let retryBody id (state: ClientSnapshot) =
        let target = state.selected

        match tryItem id state.conversations[target] with
        | Some item when item.availability = Some ContentAvailability.ReadFailed ->
            change
                target
                (mapItem id (fun item ->
                    { item with
                        availability = Some ContentAvailability.Chunked
                    }))
                state
        | _ -> state

    let fillConversationBodies (before: ClientSnapshot) (state: ClientSnapshot) =
        if not state.connected then
            state, []
        else
            let state =
                (state, state.pending)
                ||> Map.fold (fun next id request ->
                    match request.recordRead with
                    | Some read when automatic request && request.current ->
                        if activeBody request next && (currentItem request read next).IsSome then
                            next
                        elif (pendingCopyField request.target read.source read.field next).IsSome then
                            next
                        else
                            { next with
                                pending = next.pending.Add(id, { request with current = false })
                                recordProgress = next.recordProgress.Remove(request.target, read.source, read.field)
                            }
                    | _ -> next)

            let restart =
                before.active <> state.active
                || not before.connected
                || state.presentationUpdates.Contains state.selected
                || (not (obj.ReferenceEquals(before.pending, state.pending))
                    && (before.pending
                        |> Map.exists (fun id pending -> automatic pending && not (state.pending.ContainsKey id))))

            match state.active with
            | ActiveSurface.Session target when restart ->
                let capacity = 2

                let active =
                    state.pending |> Map.toSeq |> Seq.map snd |> Seq.filter automatic |> Seq.length

                if active >= capacity then
                    state, []
                else
                    let view = state.conversations[target]

                    let items =
                        Set.union view.timeline.Unread view.expanded |> Seq.choose view.items.TryFind

                    let loading =
                        state.pending
                        |> Map.toSeq
                        |> Seq.choose (fun (_, pending) ->
                            if pending.target = target then
                                pending.recordRead |> Option.map (fun read -> read.source, read.field)
                            else
                                None)
                        |> Set.ofSeq

                    items
                    |> Seq.collect (fun item ->
                        if
                            item.kind = ItemKind.Tool
                            && state.conversations[target].expanded.Contains item.id
                        then
                            ClientItem.missingToolFields item
                            |> Seq.choose (fun field ->
                                match item.retained with
                                | Some source when
                                    not (loading.Contains(source, field))
                                    && ClientItem.fieldAvailability field item = Some ContentAvailability.Chunked
                                    ->
                                    Some
                                        {
                                            source = source
                                            field = field
                                            offset = 0L
                                        }
                                | _ -> None)
                        else
                            seq {
                                if
                                    ClientItem.hasConversationBody item
                                    && item.availability = Some ContentAvailability.Chunked
                                then
                                    match item.retained, ClientItem.missingBodyField item with
                                    | Some source, Some field when not (loading.Contains(source, field)) ->
                                        yield
                                            {
                                                source = source
                                                field = field
                                                offset = 0L
                                            }
                                    | _ -> ()
                            })
                    |> Seq.truncate (capacity - active)
                    |> Seq.fold
                        (fun (next, effects) read ->
                            let next, sent = loadRecordText true false target read next
                            next, effects @ sent)
                        (state, [])
            | _ -> state, []

    let private completeText field combined (item: ClientItem) =
        let body = ClientItem.hasConversationBody item
        let primary = field = ClientItem.textField item

        let updated =
            { item with
                fullText = item.fullText.Add(field, combined)
            }

        let exact =
            if body then
                ClientItem.needsTextRead item && (ClientItem.missingBodyField updated).IsNone
            else
                primary

        let text =
            if body && exact && not primary then
                let preview =
                    item.parts
                    |> List.mapi (fun index part ->
                        match part with
                        | HistoryPart.Text text ->
                            updated.fullText.TryFind(RecordField.part index) |> Option.defaultValue text
                        | HistoryPart.Saved(_, text, _) -> text
                        | HistoryPart.Image _ -> "")

                let more =
                    updated.fullText
                    |> Map.toList
                    |> List.choose (function
                        | RecordField.Part index, text when index.value >= item.parts.Length -> Some text
                        | _ -> None)

                ClientText.ofString (String.concat "" (preview @ more))
            elif primary && (not body || exact || item.parts.IsEmpty) then
                ClientText.ofString combined
            else
                item.textContent

        { updated with
            textContent = text
            availability =
                if exact then
                    Some ContentAvailability.Exact
                else
                    item.availability
        }
        |> fun updated ->
            match field, updated.body with
            | RecordField.Arguments, ClientItemBody.Tool tool ->
                { updated with
                    body = ClientItemBody.Tool { tool with arguments = Some combined }
                }
            | _ -> updated

    let textReceived (pending: PendingRequest) id (read: RecordRead) (slice: RecordTextSlice) (next: ClientSnapshot) =
        let displayId, field = read.source.entry, read.field
        let key = pending.target, read.source, field

        let progress = next.recordProgress.TryFind key
        let offset = progress |> Option.map _.nextOffset |> Option.defaultValue 0L

        let copyField = pendingCopyField pending.target read.source field next

        let copying = copyField.IsSome

        if not pending.current then
            next, []
        elif
            (currentItem pending read next).IsNone
            || (automatic pending && not (activeBody pending next || copying))
        then
            { next with
                pendingCopy = if copying then None else next.pendingCopy
                recordProgress = next.recordProgress.Remove key
                feedback =
                    if copying then
                        requestFeedback pending id "The copied item changed before its text loaded." next
                    else
                        next.feedback
            },
            []
        elif
            slice.record <> read.source.record
            || slice.field <> field
            || read.offset <> offset
            || not (ClientProtocol.matchesTextRange (textRange offset) (progress |> Option.map _.totalBytes) slice)
        then
            let next = failedBody pending read next

            { next with
                pendingCopy = if copying then None else next.pendingCopy
                recordProgress = next.recordProgress.Remove key
                feedback =
                    if automatic pending && not copying then
                        next.feedback
                    else
                        requestFeedback pending id "Record text response did not match the requested range." next
            },
            []
        else
            let previous =
                progress
                |> Option.map _.text
                |> Option.defaultWith (fun () -> ClientText.ofString "")

            let accumulated = ClientText.append slice.text previous

            if slice.complete then
                let combined = ClientText.materialize accumulated

                let doneState =
                    { next with
                        pendingCopy = if copying then None else next.pendingCopy
                        feedback =
                            if copying && pending.target = next.selected then
                                { next.feedback with progress = None }
                            else
                                next.feedback
                        recordProgress = next.recordProgress.Remove key
                    }

                let completed =
                    change pending.target (mapItem displayId (completeText field combined)) doneState

                match copyField with
                | Some requestedField ->
                    match tryItem displayId completed.conversations[pending.target] with
                    | Some source ->
                        match copyFieldText source requestedField combined with
                        | Ok copied -> completed, [ ClientEffect.Copy(pending.target, copied) ]
                        | Error problem ->
                            { completed with
                                feedback = requestFeedback pending id problem completed
                            },
                            []
                    | None ->
                        { completed with
                            feedback = requestFeedback pending id ("The copied item is no longer available.") completed
                        },
                        []
                | _ -> completed, []
            else
                let continuing =
                    { next with
                        recordProgress =
                            next.recordProgress.Add(
                                key,
                                {
                                    nextOffset = slice.range_end
                                    totalBytes = slice.total_bytes
                                    text = accumulated
                                }
                            )
                    }

                loadRecordText
                    (automatic pending)
                    false
                    pending.target
                    { read with offset = slice.range_end }
                    continuing

    let failed (pending: PendingRequest option) (state: ClientSnapshot) =
        match
            pending
            |> Option.filter _.current
            |> Option.bind (fun request -> request.recordRead |> Option.map (fun read -> request, read))
        with
        | None -> state
        | Some(request, read) ->
            let copying =
                pendingCopyField request.target read.source read.field state |> Option.isSome

            let next = failedBody request read state

            { next with
                pendingCopy = if copying then None else next.pendingCopy
                recordProgress = next.recordProgress.Remove(request.target, read.source, read.field)
            }

    let silentFailure (pending: PendingRequest) state =
        pending.recordRead
        |> Option.exists (fun read ->
            not pending.current
            || (automatic pending
                && (pendingCopyField pending.target read.source read.field state).IsNone))
