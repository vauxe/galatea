namespace Galatea.Tui

open System
open System.Text.Json
open Galatea.Protocol

/// Conversation identity and merging of local, delivered, and retained items.
module internal ClientConversations =
    let fresh workdir =
        { session = None
          workdir = workdir
          gitBranchCache = None
          gitBranchRequest = None
          modelChoice = BindingChoice.Inherited None
          effortChoice = BindingChoice.Inherited None
          items = Map.empty
          includedInputs = Set.empty
          displayOrder = []
          toolDetails = Map.empty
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
          references = []
          reader = None
          readerVisible = false }

    let change target (transform: Conversation -> Conversation) state =
        let current =
            state.conversations.TryFind target |> Option.defaultValue (fresh state.workdir)

        let changed = transform current

        let changed =
            if current.workdir <> changed.workdir || current.session <> changed.session then
                { changed with
                    gitBranchCache = None
                    gitBranchRequest = None }
            else
                changed

        if obj.ReferenceEquals(current, changed) && state.conversations.ContainsKey target then
            state
        else
            { state with
                conversations = state.conversations.Add(target, changed)
                presentationUpdates = state.presentationUpdates.Add target }

    let tryItem id (view: Conversation) =
        view.items.TryFind id
        |> Option.orElseWith (fun () ->
            view.toolDetails
            |> Map.toSeq
            |> Seq.collect snd
            |> Seq.tryFind (fun item -> item.id = id))

    let mapItem id changeItem (view: Conversation) =
        { view with
            items = view.items |> Map.change id (Option.map changeItem)
            toolDetails =
                view.toolDetails
                |> Map.map (fun _ records ->
                    records |> List.map (fun item -> if item.id = id then changeItem item else item)) }

    let keyFor session state =
        state.conversations
        |> Map.toSeq
        |> Seq.tryFind (fun (key, value) -> key = session || value.session = Some session)
        |> Option.map fst
        |> Option.defaultValue session

    let item id kind label text source state =
        { id = id
          kind = kind
          label = label
          tool = None
          textContent = ClientText.ofString text
          source = source
          state = state
          call = None
          turn = None

          record = None
          arguments = None
          summary = None
          parts = []
          availability = None
          partCount = None
          fullText = Map.empty
          contentSlices = Map.empty
          metadata = None }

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
                            |> Map.change displayId (Option.map (fun item -> { item with state = delivery })) })
                state

    let sharedShell (state: ClientSnapshot) (view: Conversation) (entry: ClientItem) =
        match state.shellInputs.TryFind entry.id with
        | Some displayId ->
            match view.items.TryFind displayId with
            | Some existing ->
                { existing with
                    source = entry.source
                    state = ItemState.Shared }
            | None ->
                { entry with
                    id = displayId
                    kind = ItemKind.Shell
                    state = ItemState.Shared
                    label = "User shell" }
        | None -> entry

    let mergeItem (previous: ClientItem option) (entry: ClientItem) =
        match previous with
        | None -> entry
        | Some prior ->
            let stale =
                match prior.source, entry.source with
                | ClientItemSource.Record before, ClientItemSource.Record after -> before > after
                | ClientItemSource.Record _, _ -> true
                | ClientItemSource.Reply _, ClientItemSource.Local -> true
                | _ -> false

            if stale then
                prior
            else
                // Exact reads belong to a specific record, not to a display slot
                // that a newer tool CallObservation can reuse.
                let sameRecord =
                    (prior.record.IsSome && prior.record = entry.record)
                    || prior.kind = ItemKind.Assistant
                    || prior.kind = ItemKind.Reasoning

                let samePosition =
                    prior.recordPosition.IsSome && prior.recordPosition = entry.recordPosition

                let entry =
                    if sameRecord then
                        { entry with
                            fullText = prior.fullText
                            contentSlices = prior.contentSlices
                            arguments = prior.fullText.TryFind RecordField.Arguments |> Option.orElse entry.arguments }
                    else
                        entry

                if sameRecord && prior.fullText.ContainsKey RecordField.Text then
                    { entry with
                        textContent = prior.textContent
                        availability = Some ContentAvailability.Exact }
                elif
                    samePosition
                    && prior.state = ItemState.Complete
                    && (prior.availability = Some ContentAvailability.Exact
                        || entry.availability.IsNone
                        || entry.availability = Some ContentAvailability.Chunked
                        || entry.availability = Some ContentAvailability.Unavailable)
                then
                    prior
                elif
                    sameRecord
                    && prior.availability = Some ContentAvailability.Provisional
                    && entry.availability = Some ContentAvailability.Chunked
                then
                    { entry with
                        textContent = prior.textContent
                        availability = Some ContentAvailability.Provisional }
                else
                    entry

    let add target entry state =
        change
            target
            (fun view ->
                let entry = sharedShell state view entry
                ConversationItems.put (mergeItem (view.items.TryFind entry.id) entry) view)
            state

    let ofHistoryItem (entry: HistoryItem) =
        let nonempty value =
            if String.IsNullOrEmpty value then None else Some value


        { id = entry.id
          kind = entry.kind
          label = entry.label
          tool = entry.tool
          textContent = entry.text |> Option.defaultValue "" |> ClientText.ofString
          source = ClientItemSource.Record entry.sequence
          state = entry.state |> Option.defaultValue ItemState.None
          call = entry.call |> Option.bind nonempty
          turn = entry.turn |> Option.bind nonempty

          record = entry.record
          arguments = entry.arguments |> Option.bind nonempty
          summary = entry.summary
          parts = entry.parts
          availability =
            if entry.availability = ContentAvailability.Other "" then
                None
            else
                Some entry.availability
          partCount = Some(int64 entry.part_count)
          fullText = Map.empty
          contentSlices = Map.empty
          metadata = entry.metadata }
        |> fun item ->
            if ClientItem.isShell item then
                { item with state = ItemState.Shared }
            else
                item
