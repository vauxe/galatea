namespace Galatea.Tui

open System.Text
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
                            read.field,
                            { offset = read.offset
                              maximumBytes = 16384 }
                        ) }
                )

            let context = RequestContext.RecordText read.source.entry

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
                |> Option.map fst
                |> Option.defaultValue 0L

            loadRecordText
                true
                target
                { source = source
                  field = field
                  offset = offset }
                state
        | Some(_, None) ->
            { state with
                feedback = localFeedback ClientOperation.RecordText "This item has no retained record identity." state },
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
                        value.availability = Some ContentAvailability.Chunked
                        || (sourceField = ClientItem.textField value
                            && (value.parts
                                |> List.exists (function
                                    | HistoryPart.Text _ -> false
                                    | _ -> true)))
                    then
                        None
                    elif sourceField = ClientItem.textField value then
                        Some value.text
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
                    feedback = localFeedback ClientOperation.Copy problem state },
                []
        | None, _, Some source when state.connected ->
            let loading =
                { state with
                    pendingCopy =
                        Some
                            { target = state.selected
                              source = source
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
            slice.record <> read.source.record
            || slice.field <> field
            || slice.range_start <> read.offset
            || slice.range_start <> offset
            || slice.range_end < offset
            || slice.total_bytes < slice.range_end
            || slice.range_end - offset <> int64 (Encoding.UTF8.GetByteCount slice.text)
            || slice.complete <> (slice.range_end = slice.total_bytes)
            || (not slice.complete && slice.range_end = offset)
        then
            { next with
                pendingCopy = if copying then None else next.pendingCopy
                recordProgress = next.recordProgress.Remove key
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
                            if copying && pending.target = next.selected then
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
                                        if field = ClientItem.textField item then
                                            ClientText.ofString combined
                                        else
                                            item.textContent
                                    arguments =
                                        if field = RecordField.Arguments then
                                            Some combined
                                        else
                                            item.arguments
                                    availability =
                                        if field = ClientItem.textField item then
                                            Some ContentAvailability.Exact
                                        else
                                            item.availability
                                    fullText = item.fullText.Add(field, combined) }))
                        doneState

                match copyField with
                | Some requestedField ->
                    match tryItem displayId completed.conversations[pending.target] with
                    | Some source ->
                        match copyFieldText source requestedField combined with
                        | Ok copied -> completed, [ ClientEffect.Copy(pending.target, copied) ]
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
