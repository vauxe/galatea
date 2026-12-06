namespace Galatea.Tui

open System
open Galatea.Protocol

/// Conversation identity and merging of local, delivered, and retained items.
module internal ClientConversations =
    let fresh workdir =
        {
            binding =
                Conversation.Draft
                    {
                        workdir = workdir
                        setup = DraftSetup.empty
                        options =
                            {
                                provider = BindingChoice.Inherited None
                                model = BindingChoice.Inherited None
                                effort = BindingChoice.Inherited None
                            }
                    }
            previousPermissionMode = None
            gitBranchCache = None
            gitBranchRequest = None
            timeline = ConversationTimeline.Empty
            cursor = None
            historyLoaded = false
            historyThrough = None
            historyRepair = None
            historyRequest = None
            desiredHistoryTarget = None
            reveal = None
            expanded = Set.empty
            shellMode = false
            shareShell = true
            shellRunning = None
            shellPending = false
            shellHistory = []
            shellInputs = Map.empty
            queued = []
            attachments = []
            capabilities = None
        }

    let current target state =
        state.conversations.TryFind target
        |> Option.defaultWith (fun () -> fresh state.workdir)

    let private commit target (current: ConversationState) (changed: ConversationState) (state: ClientSnapshot) =
        let changed =
            if
                current.Workdir(state.sessions) <> changed.Workdir(state.sessions)
                || current.session <> changed.session
            then
                { changed with
                    gitBranchCache = None
                    gitBranchRequest = None
                }
            else
                changed

        if obj.ReferenceEquals(current, changed) && state.conversations.ContainsKey target then
            state
        else
            { state with
                conversations = state.conversations.Add(target, changed)
                presentationUpdates = state.presentationUpdates.Add target
            }

    let change target (transform: ConversationState -> ConversationState) state =
        let before = current target state
        commit target before (transform before) state

    let tryItem id (view: ConversationState) = view.items.TryFind id

    let mapItem id changeItem (view: ConversationState) =
        match view.items.TryFind id with
        | Some item -> ConversationState.updateTimeline (ConversationTimeline.put (changeItem item)) view
        | None -> view

    let keyFor session state =
        state.conversations
        |> Map.toSeq
        |> Seq.tryFind (fun (key, value) -> key = session || value.session = Some session)
        |> Option.map fst
        |> Option.defaultValue session

    let item id kind label text source state =
        ({
            id = id
            label = label
            textContent = ClientText.ofString text
            source = source
            state = state
            call = None
            turn = None
            record = None
            parts = []
            availability = None
            partCount = None
            fullText = Map.empty
            body = ClientItemBody.create kind text
        })

    let shellDelivery target origin delivery state =
        match origin with
        | MessageOrigin.Composer -> state
        | MessageOrigin.Shell displayId ->
            change target (mapItem displayId (fun item -> { item with state = delivery })) state

    let private sharedShell (shellInputs: Map<string, string>) (items: Map<string, ClientItem>) (entry: ClientItem) =
        match shellInputs.TryFind entry.id with
        | Some displayId ->
            match items.TryFind displayId with
            | Some existing ->
                { existing with
                    source = entry.source
                    state = ItemState.Shared
                }
            | None ->
                ({ entry with
                    id = displayId
                    state = ItemState.Shared
                    label = "User shell"
                 }
                 |> ClientItem.kind (ItemKind.Shell))
        | None -> entry

    let mergeItem (previous: ClientItem option) (entry: ClientItem) =
        match previous with
        | None -> entry
        | Some prior ->
            let stale =
                match prior.source, entry.source with
                | ClientItemSource.Record before, ClientItemSource.Record after -> before > after
                | ClientItemSource.Record _, _ -> true
                | _ -> false

            if stale then
                prior
            else
                // Exact reads belong to a specific record, not to a display slot
                // that a newer tool CallObservation can reuse.
                let sameRecord = prior.record.IsSome && prior.record = entry.record

                let samePosition =
                    prior.recordPosition.IsSome && prior.recordPosition = entry.recordPosition

                let entry =
                    if sameRecord then
                        let next = { entry with fullText = prior.fullText }

                        match next.body with
                        | ClientItemBody.Tool tool ->
                            { next with
                                body =
                                    ClientItemBody.Tool
                                        { tool with
                                            arguments =
                                                prior.fullText.TryFind RecordField.Arguments
                                                |> Option.orElse tool.arguments
                                        }
                            }
                        | _ -> next
                    else
                        entry

                let carriesBody =
                    sameRecord
                    && ClientItem.hasConversationBody entry
                    && entry.availability = Some ContentAvailability.Chunked
                    && (prior.availability = Some ContentAvailability.ReadFailed
                        || prior.availability = Some ContentAvailability.Exact)

                let carriesStream =
                    entry.kind = ItemKind.Assistant
                    && entry.availability = Some ContentAvailability.Chunked
                    && prior.turn = entry.turn
                    && (sameRecord || prior.source = ClientItemSource.Local)
                    && (match entry.parts with
                        | HistoryPart.Text prefix :: _ ->
                            ClientText.length prior.textContent > ClientText.length entry.textContent
                            && prior.text.StartsWith(prefix, System.StringComparison.Ordinal)
                        | _ -> false)

                if carriesBody then
                    { entry with
                        textContent = prior.textContent
                        availability = prior.availability
                    }
                elif carriesStream then
                    { entry with
                        textContent = prior.textContent
                    }
                elif
                    sameRecord
                    && prior.fullText.ContainsKey(ClientItem.textField prior)
                    && not (ClientItem.hasConversationBody entry)
                then
                    { entry with
                        textContent = prior.textContent
                        availability = Some ContentAvailability.Exact
                    }
                elif
                    samePosition
                    && prior.state = ItemState.Complete
                    && not (ClientItem.hasConversationBody entry)
                    && (prior.availability = Some ContentAvailability.Exact
                        || entry.availability.IsNone
                        || entry.availability = Some ContentAvailability.Chunked)
                then
                    prior
                else
                    entry

    let private writeEntries historical target entries (state: ClientSnapshot) =
        let before = current target state

        let items, changed =
            ((before.items, []), entries)
            ||> List.fold (fun (items, changed) entry ->
                let entry = sharedShell before.shellInputs items entry
                let existing = items.TryFind entry.id
                let merged = mergeItem existing entry

                match existing with
                | Some shown when
                    obj.ReferenceEquals(shown, merged)
                    || (ClientText.length shown.textContent = ClientText.length merged.textContent
                        && shown = merged)
                    ->
                    items, changed
                | _ -> items.Add(merged.id, merged), merged :: changed)

        let changed =
            changed
            |> List.rev
            |> List.distinctBy _.id
            |> List.map (fun item -> items[item.id])

        if changed.IsEmpty then
            state
        else
            let update =
                if historical then
                    ConversationTimeline.mergeHistory changed
                else
                    ConversationTimeline.appendLive changed

            commit target before (ConversationState.updateTimeline update before) state

    let addEntries target entries = writeEntries false target entries

    let mergeHistory target entries = writeEntries true target entries

    let add target entry = addEntries target [ entry ]
