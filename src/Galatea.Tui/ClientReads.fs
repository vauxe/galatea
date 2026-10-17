namespace Galatea.Tui

open Galatea.Protocol

/// Retained reads own chunk progression, source validation, and deferred copying.
module internal ClientReads =
    open ClientConversations
    open ClientRequests

    let private copySourceField field =
        if field = "output" then "text" else field

    let private pendingCopyField target displayId record field state =
        state.pendingCopy
        |> Option.bind (fun (copyTarget, copyId, copyRecord, requestedField) ->
            if
                copyTarget = target
                && copyId = displayId
                && copyRecord = record
                && copySourceField requestedField = field
            then
                Some requestedField
            else
                None)

    let loadRecordText target displayId record field offset state =
        let session = state.conversations[target].session

        let alreadyLoading =
            state.pending
            |> Map.exists (fun _ pending ->
                pending.target = target
                && (pending.recordRead
                    |> Option.exists (fun read -> read.entry = displayId && read.record = record && read.field = field)))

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
                            record,
                            Some displayId,
                            field,
                            { offset = offset
                              maximumBytes = 16384 }
                        ) }
                )

            sendAs
                target
                (PendingPurpose.RecordText
                    { entry = displayId
                      record = record
                      field = field
                      offset = offset })
                request
                state

    let private loadContentPart target displayId record index digest offset state =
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

            sendAs
                target
                (PendingPurpose.ContentBytes
                    { entry = displayId
                      record = record
                      part = index
                      digest = digest
                      offset = offset })
                request
                state

    let private copyFieldText (item: ClientItem) field text =
        if field = "output" then
            ClientItem.outputText item text
        else
            Ok text

    let loadText displayId field (state: ClientSnapshot) =

        let view = state.conversations[state.selected]

        match tryItem displayId view with
        | None -> state, []
        | Some item when item.fullText.ContainsKey field -> state, []
        | Some item ->
            let record = item.record |> Option.defaultValue displayId

            let offset =
                state.recordProgress.TryFind(state.selected, displayId, record, field)
                |> Option.map fst
                |> Option.defaultValue 0L

            loadRecordText state.selected displayId record field offset state

    let loadPart displayId index (state: ClientSnapshot) =

        let view = state.conversations[state.selected]

        match tryItem displayId view with
        | Some item when index >= 0 && index < item.parts.Length ->
            let part = item.parts[index]
            let digest = part.digest |> Option.defaultValue ""
            let record = item.record |> Option.defaultValue displayId

            let alreadyLoading =
                state.pending
                |> Map.exists (fun _ pending ->
                    pending.target = state.selected
                    && (pending.contentRead
                        |> Option.exists (fun read ->
                            read.entry = displayId && read.record = record && read.part = index)))

            if alreadyLoading then
                state, []
            elif digest = "" then
                { state with
                    feedback = localFeedback "content_bytes" "This part has no retained content digest." state },
                []
            else
                let offset =
                    item.contentSlices.TryFind index
                    |> Option.map _.range_end
                    |> Option.defaultValue 0L

                match item.contentSlices.TryFind index with
                | Some slice when slice.complete -> state, []
                | _ -> loadContentPart state.selected displayId record index digest offset state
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
                        value.availability = Some "chunked"
                        || value.availability = Some "provisional"
                        || value.availability = Some "unavailable"
                        || (sourceField = "text"
                            && (value.parts |> List.exists (fun part -> part.kind <> "text")))
                    then
                        None
                    elif sourceField = "text" then
                        Some value.text
                    elif sourceField = "arguments" then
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
                    feedback = localFeedback "copy" problem state },
                []
        | None, Some item when item.availability <> Some "unavailable" && state.connected ->
            let loading =
                { state with
                    pendingCopy = Some(state.selected, displayId, item.record |> Option.defaultValue displayId, field)
                    feedback = ClientFeedback.progress "Loading text to copy…" state.feedback }

            loadText displayId sourceField loading
        | _ ->
            { state with
                pendingCopy = None
                feedback =
                    localFeedback
                        "copy"
                        (if state.connected then
                             "Full text is unavailable."
                         else
                             "Disconnected; reconnect before copying retained text.")
                        state },
            []

    let contentReceived (pending: PendingRequest) id data (next: ClientSnapshot) =

        let read = pending.contentRead.Value
        let displayId, record, index = read.entry, read.record, read.part
        let digest, offset = read.digest, read.offset

        let currentSource =
            next.conversations.TryFind pending.target
            |> Option.bind (tryItem displayId)
            |> Option.exists (fun item ->
                (item.record |> Option.defaultValue displayId) = record
                && (item.parts |> List.tryItem index |> Option.bind _.digest) = Some digest)

        let slice = ContentSlice.tryDecode data |> Result.toOption

        if not currentSource then
            next, []
        elif
            slice
            |> Option.exists (fun value -> value.digest = digest && value.range_start = offset)
            |> not
        then
            { next with
                feedback = requestFeedback pending id ("Content bytes did not match the requested range.") next },
            []
        else
            change
                pending.target
                (mapItem displayId (fun item ->
                    { item with
                        contentSlices = item.contentSlices.Add(index, slice.Value) }))
                next,
            []

    let textReceived (pending: PendingRequest) id data (next: ClientSnapshot) =

        let read = pending.recordRead.Value
        let displayId, record, field = read.entry, read.record, read.field
        let key = pending.target, displayId, record, field

        let offset, previous =
            next.recordProgress.TryFind key
            |> Option.defaultValue (0L, ClientText.ofString "")

        let slice = RecordTextSlice.tryDecode data |> Result.toOption

        let copyField = pendingCopyField pending.target displayId record field next

        let copying = copyField.IsSome

        let currentRecord =
            next.conversations.TryFind pending.target
            |> Option.bind (tryItem displayId)
            |> Option.map (fun item -> item.record |> Option.defaultValue displayId)

        if currentRecord <> Some record then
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
            slice
            |> Option.exists (fun value ->
                value.entry = displayId
                && value.field = field
                && value.range_start = read.offset
                && value.range_start = offset)
            |> not
        then
            { next with
                pendingCopy = if copying then None else next.pendingCopy
                feedback = requestFeedback pending id ("Record text response did not match the requested range.") next },
            []
        else
            let slice = slice.Value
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
                            if (item.record |> Option.defaultValue displayId) <> record then
                                item
                            else
                                { item with
                                    textContent =
                                        if field = "text" then
                                            ClientText.ofString combined
                                        else
                                            item.textContent
                                    arguments =
                                        if field = "arguments" then
                                            Some combined
                                        else
                                            item.arguments
                                    availability = if field = "text" then Some "exact" else item.availability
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

                loadRecordText pending.target displayId record field slice.range_end continuing

    let failed (pending: PendingRequest option) (state: ClientSnapshot) =
        match
            pending
            |> Option.bind (fun request -> request.recordRead |> Option.map (fun read -> request.target, read))
        with
        | None -> state
        | Some(target, read) ->
            let copying =
                pendingCopyField target read.entry read.record read.field state |> Option.isSome

            { state with
                pendingCopy = if copying then None else state.pendingCopy
                recordProgress = state.recordProgress.Remove(target, read.entry, read.record, read.field) }
