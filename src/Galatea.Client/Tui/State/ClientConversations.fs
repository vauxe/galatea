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
                        setup = DraftSetup.empty
                        options =
                            {
                                provider = BindingChoice.Inherited None
                                model = BindingChoice.Inherited None
                                effort = BindingChoice.Inherited None
                            }
                    }
            previousPermissionMode = None
            workdir = workdir
            gitBranchCache = None
            gitBranchRequest = None
            items = Map.empty
            displayOrder = System.Collections.Immutable.ImmutableList<string>.Empty
            cursor = None
            historyLoaded = false
            historyThrough = None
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

    let change target (transform: ConversationState -> ConversationState) state =
        let current =
            state.conversations.TryFind target |> Option.defaultValue (fresh state.workdir)

        let changed = transform current

        let changed =
            if current.workdir <> changed.workdir || current.session <> changed.session then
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

    let tryItem id (view: ConversationState) = view.items.TryFind id

    let mapItem id changeItem (view: ConversationState) =
        { view with
            items = view.items |> Map.change id (Option.map changeItem)
        }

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
            change
                target
                (fun view ->
                    { view with
                        items =
                            view.items
                            |> Map.change displayId (Option.map (fun item -> { item with state = delivery }))
                    })
                state

    let sharedShell (view: ConversationState) (entry: ClientItem) =
        match view.shellInputs.TryFind entry.id with
        | Some displayId ->
            match view.items.TryFind displayId with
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
                        | ClientItemBody.Tool _ ->
                            next
                            |> ClientItem.arguments (
                                prior.fullText.TryFind RecordField.Arguments |> Option.orElse entry.arguments
                            )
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

    let add target entry state =
        change
            target
            (fun view ->
                let entry = sharedShell view entry
                ConversationItems.put (mergeItem (view.items.TryFind entry.id) entry) view)
            state
