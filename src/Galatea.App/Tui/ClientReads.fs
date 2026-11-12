namespace Galatea.Tui

open Galatea.Protocol

/// Retained reads own chunk progression, source validation, and deferred copying.
module internal ClientReads =
    open ClientConversations
    open ClientRequests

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

    let private loadRecordText initiatedByUser target (read: RecordRead) state =
        let session = state.conversations[target].session

        let alreadyLoading =
            state.pending
            |> Map.exists (fun _ pending ->
                pending.target = target
                && (pending.recordRead
                    |> Option.exists (fun pending -> pending.source = read.source && pending.field = read.field)))

        match session with
        | _ when alreadyLoading -> state, []
        | None -> state, []
        | Some session ->
            let id, state = requestId state

            let request =
                Request.ReadHistory(
                    id,
                    { session = session
                      view =
                        HistoryReadView.RecordText(
                            read.source.record,
                            Some read.source.entry,
                            read.field,
                            { offset = read.offset
                              maximumBytes = 16384 }
                        ) }
                )

            if initiatedByUser then
                sendAs target None RequestContext.Default request state
            else
                sendBackground target None RequestContext.Default request state

    let private loadContentPart target (source: ContentReadTarget) digest offset state =
        match state.conversations[target].session with
        | None -> state, []
        | Some session ->
            let id, state = requestId state

            let request =
                Request.ReadHistory(
                    id,
                    { session = session
                      view =
                        HistoryReadView.ContentBytes(
                            digest,
                            { offset = offset
                              maximumBytes = 16384 }
                        ) }
                )

            sendAs target None (RequestContext.ContentBytes source) request state

    let private copyFieldText (item: ClientItem) field text =
        if field = CopyContent.ShellOutput then
            ClientItem.outputText item text
        else
            Ok text

    let private loadTextWith initiatedByUser target displayId field (state: ClientSnapshot) =

        let view = state.conversations[target]

        match tryItem displayId view with
        | None -> state, []
        | Some item when item.fullText.ContainsKey field -> state, []
        | Some item when item.retained.IsSome ->
            let source = item.retained.Value

            let offset =
                state.recordProgress.TryFind(target, source, field)
                |> Option.map fst
                |> Option.defaultValue 0L

            loadRecordText
                initiatedByUser
                target
                { source = source
                  field = field
                  offset = offset }
                state
        | Some _ ->
            { state with
                feedback = localFeedback ClientOperation.RecordText "This item has no retained record identity." state },
            []

    let loadTextFor target displayId field (state: ClientSnapshot) =
        loadTextWith false target displayId field state

    let loadText displayId field (state: ClientSnapshot) =
        loadTextWith true state.selected displayId field state

    let loadPart displayId index (state: ClientSnapshot) =

        let view = state.conversations[state.selected]

        match tryItem displayId view with
        | Some item when index >= 0 && index < item.parts.Length ->
            let part = item.parts[index]
            let digest = part.digest |> Option.defaultValue ""
            let record = item.record

            let alreadyLoading =
                state.pending
                |> Map.exists (fun _ pending ->
                    pending.target = state.selected
                    && (pending.contentRead
                        |> Option.exists (fun (read, _, _) ->
                            read.entry = displayId && read.record = record && read.part = index)))

            if alreadyLoading then
                state, []
            elif digest = "" then
                { state with
                    feedback =
                        localFeedback ClientOperation.ContentBytes "This part has no retained content digest." state },
                []
            else
                let offset =
                    item.contentSlices.TryFind index
                    |> Option.map _.range_end
                    |> Option.defaultValue 0L

                match item.contentSlices.TryFind index with
                | Some slice when slice.complete -> state, []
                | _ ->
                    loadContentPart
                        state.selected
                        { entry = displayId
                          record = record
                          part = index }
                        digest
                        offset
                        state
        | _ -> state, []

    let copyItem displayId field (state: ClientSnapshot) =

        let item = tryItem displayId state.conversations[state.selected]
        let sourceField = copySourceField field

        let content =
            item
            |> Option.bind (fun value ->
                value.fullText.TryFind sourceField
                |> Option.orElseWith (fun () ->
                    if
                        value.availability = Some ContentAvailability.Chunked
                        || value.availability = Some ContentAvailability.Provisional
                        || value.availability = Some ContentAvailability.Unavailable
                        || (sourceField = RecordField.Text
                            && (value.parts |> List.exists (fun part -> part.kind <> ContentPartKind.Text)))
                    then
                        None
                    elif sourceField = RecordField.Text then
                        Some value.text
                    elif sourceField = RecordField.Arguments then
                        value.arguments
                    else
                        None))

        match content, item with
        | Some text, Some source ->
            match copyFieldText source field text with
            | Ok copied -> { state with pendingCopy = None }, [ ClientEffect.Copy copied ]
            | Error problem ->
                { state with
                    pendingCopy = None
                    feedback = localFeedback ClientOperation.Copy problem state },
                []
        | None, Some item when
            item.retained.IsSome
            && item.availability <> Some ContentAvailability.Unavailable
            && state.connected
            ->
            let loading =
                { state with
                    pendingCopy =
                        Some
                            { target = state.selected
                              source = item.retained.Value
                              field = field }
                    feedback = ClientFeedback.progress "Loading text to copy…" state.feedback }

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
                             "Disconnected; reconnect before copying retained text.")
                        state },
            []

    let contentReceived
        (pending: PendingRequest)
        id
        (read: ContentReadTarget, digest, range: HistoryRange)
        (slice: ContentSlice)
        (next: ClientSnapshot)
        =
        let displayId, record, index = read.entry, read.record, read.part

        let currentSource =
            next.conversations.TryFind pending.target
            |> Option.bind (tryItem displayId)
            |> Option.exists (fun item ->
                item.record = record
                && (item.parts |> List.tryItem index |> Option.bind _.digest) = Some digest)

        if not currentSource then
            next, []
        elif slice.digest <> digest || slice.range_start <> range.offset then
            { next with
                feedback = requestFeedback pending id ("Content bytes did not match the requested range.") next },
            []
        else
            change
                pending.target
                (mapItem displayId (fun item ->
                    { item with
                        contentSlices = item.contentSlices.Add(index, slice) }))
                next,
            []

    let textReceived (pending: PendingRequest) id (read: RecordRead) (slice: RecordTextSlice) (next: ClientSnapshot) =
        let displayId, field = read.source.entry, read.field
        let key = pending.target, read.source, field

        let offset, previous =
            next.recordProgress.TryFind key
            |> Option.defaultValue (0L, ClientText.ofString "")

        let copyField = pendingCopyField pending.target read.source field next

        let copying = copyField.IsSome

        let currentSource =
            next.conversations.TryFind pending.target
            |> Option.bind (tryItem displayId)
            |> Option.bind _.retained

        if currentSource <> Some read.source then
            { next with
                pendingCopy = if copying then None else next.pendingCopy
                recordProgress = next.recordProgress.Remove key
                feedback =
                    if copying then
                        requestFeedback pending id "The copied item changed before its text loaded." next
                    else
                        next.feedback },
            []
        elif
            slice.entry <> displayId
            || slice.field <> field
            || slice.range_start <> read.offset
            || slice.range_start <> offset
        then
            { next with
                pendingCopy = if copying then None else next.pendingCopy
                feedback = requestFeedback pending id ("Record text response did not match the requested range.") next },
            []
        else
            let accumulated = ClientText.append slice.text previous

            if slice.complete then
                let combined = ClientText.materialize accumulated

                let doneState =
                    { next with
                        pendingCopy = if copying then None else next.pendingCopy
                        feedback =
                            if copying then
                                { next.feedback with transient = None }
                            else
                                next.feedback
                        recordProgress = next.recordProgress.Remove key }

                let completed =
                    change
                        pending.target
                        (mapItem displayId (fun item ->
                            if item.retained <> Some read.source then
                                item
                            else
                                { item with
                                    textContent =
                                        if field = RecordField.Text then
                                            ClientText.ofString combined
                                        else
                                            item.textContent
                                    arguments =
                                        if field = RecordField.Arguments then
                                            Some combined
                                        else
                                            item.arguments
                                    availability =
                                        if field = RecordField.Text then
                                            Some ContentAvailability.Exact
                                        else
                                            item.availability
                                    fullText = item.fullText.Add(field, combined) }))
                        doneState

                match copyField with
                | Some requestedField when next.selected = pending.target ->
                    match tryItem displayId completed.conversations[pending.target] with
                    | Some source ->
                        match copyFieldText source requestedField combined with
                        | Ok copied -> completed, [ ClientEffect.Copy copied ]
                        | Error problem ->
                            { completed with
                                feedback = requestFeedback pending id problem completed },
                            []
                    | None ->
                        { completed with
                            feedback = requestFeedback pending id ("The copied item is no longer available.") completed },
                        []
                | _ -> completed, []
            else
                let continuing =
                    { next with
                        recordProgress = next.recordProgress.Add(key, (slice.range_end, accumulated)) }

                loadRecordText false pending.target { read with offset = slice.range_end } continuing

    let failed (pending: PendingRequest option) (state: ClientSnapshot) =
        match
            pending
            |> Option.bind (fun request -> request.recordRead |> Option.map (fun read -> request.target, read))
        with
        | None -> state
        | Some(target, read) ->
            let copying = pendingCopyField target read.source read.field state |> Option.isSome

            { state with
                pendingCopy = if copying then None else state.pendingCopy
                recordProgress = state.recordProgress.Remove(target, read.source, read.field) }
