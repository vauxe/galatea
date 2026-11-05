namespace Galatea.Tui

open Galatea.Protocol

open System
open System.Text.Json
open Galatea.Terminal

/// Pure transcript projection and layout preparation, separate from host resources.
module ClientPresentation =
    // References depend on the immutable item map, not on each Call status.
    // Weak keys let old conversation revisions retire with their owners.
    let private callReferences =
        System.Runtime.CompilerServices.ConditionalWeakTable<
            Map<string, ClientItem>,
            System.Collections.Generic.HashSet<string>
         >()

    let private safe (text: string) =
        let mutable index = 0

        while index < text.Length
              && (not (Char.IsControl text[index]) || text[index] = '\n' || text[index] = '\t') do
            index <- index + 1

        if index = text.Length then
            text
        else
            text
            |> Seq.filter (fun c -> not (Char.IsControl c) || c = '\n' || c = '\t')
            |> Seq.toArray
            |> String

    let private shellOutput =
        ClientItem.displayText "Output preview unavailable · View output."

    let private shellWarnings (item: ClientItem) =
        item.metadata
        |> Option.map (fun metadata ->
            [ if ClientJson.field "captured" metadata |> Option.isSome then
                  if not (ClientJson.flag "captured" metadata) then
                      "Output was not captured"
              if ClientJson.flag "screen_omitted" metadata then
                  "Screen-control output omitted"
              if ClientJson.flag "partial" metadata then
                  "Output capture partial"
              if ClientJson.flag "truncated" metadata then
                  "Output capture limit reached" ])
        |> Option.defaultValue []

    let private toolOutput target text (item: ClientItem) =
        let exactText = item.fullText.TryFind RecordField.Text

        let body =
            if not item.parts.IsEmpty then
                ToolPresentation.readableToolParts
                    target
                    (fun index value ->
                        if index = 0 then
                            ToolPresentation.readableOutput target value
                        else
                            ToolPresentation.literal value)
                    item
            else
                match exactText with
                | Some value -> ToolPresentation.readableOutput target value
                | None when text <> "" && item.arguments <> Some text -> ToolPresentation.readableOutput target text
                | None -> ""

        let availability =
            match item.availability with
            | Some ContentAvailability.Chunked when exactText.IsNone ->
                [ "Partial output · retained text is longer than this preview." ]
            | Some ContentAvailability.Provisional -> [ "Received text · verifying retained content." ]
            | Some ContentAvailability.Unavailable -> [ "Retained content is unavailable." ]
            | _ -> []

        body :: availability
        |> List.filter (String.IsNullOrEmpty >> not)
        |> String.concat "\n\n"

    let private toolRecords
        (calls: Map<string, Galatea.Protocol.CallSnapshot>)
        (conversation: Conversation)
        (item: ClientItem)
        =
        let currentPosition =
            [ item.recordPosition
              item.call |> Option.bind calls.TryFind |> Option.map _.sequence ]
            |> List.choose id
            |> List.fold max 0L

        item.call
        |> Option.bind conversation.toolDetails.TryFind
        |> Option.filter (
            List.exists (fun record ->
                record.recordPosition
                |> Option.exists (fun position -> position >= currentPosition))
        )
        |> Option.defaultValue []

    let private callArguments (calls: Map<string, CallSnapshot>) (item: ClientItem) =
        item.fullText.TryFind RecordField.Arguments
        |> Option.orElse item.arguments
        |> Option.orElseWith (fun () -> item.call |> Option.bind calls.TryFind |> Option.bind _.arguments)

    let private toolApproval (calls: Map<string, CallSnapshot>) (item: ClientItem) =
        item.call
        |> Option.bind calls.TryFind
        |> Option.bind _.approval
        |> Option.orElseWith (fun () ->
            item.metadata
            |> Option.bind (fun metadata ->
                match metadata.TryGetProperty "approval" with
                | true, value ->
                    try
                        value.Deserialize<ApprovalSnapshot>() |> Option.ofObj
                    with :? JsonException ->
                        None
                | _ -> None))

    let private hostRequestText calls item =
        callArguments calls item |> Option.bind ToolPresentation.hostRequest

    let private toolText calls conversation item itemText target problem =
        let projection =
            ToolPresentation.detailProjection target item (toolRecords calls conversation item)

        let latestObservation =
            projection.records
            |> List.filter (fun record -> record.kind = ItemKind.Observation)
            |> List.tryLast

        let resultItem =
            latestObservation
            |> Option.orElseWith (fun () ->
                if itemText <> "" && item.arguments <> Some itemText then
                    Some item
                else
                    None)

        let resultState =
            latestObservation
            |> Option.map _.state
            |> Option.orElseWith (fun () ->
                if
                    item.state = ItemState.None
                    || item.state = ItemState.Complete
                    || item.state = ItemState.Returned
                    || item.state = ItemState.Settled
                then
                    None
                else
                    Some item.state)

        let result =
            let noOutput =
                match resultState with
                | Some state when state = ItemState.Running || state = ItemState.Streaming ->
                    "No output is available yet."
                | Some state when state = ItemState.Failed || state = ItemState.Blocked ->
                    "The observation failed without retained output."
                | Some state when
                    state = ItemState.Waiting
                    || state = ItemState.Unknown
                    || state = ItemState.Indeterminate
                    ->
                    "No output is available yet; the outcome remains unresolved."
                | _ -> "No output was retained."

            match resultItem with
            | Some source ->
                let sourceText = if source.id = item.id then itemText else source.text
                let body = toolOutput target sourceText source
                [ if body = "" then noOutput else body ]
            | None when resultState.IsSome -> [ noOutput ]
            | None -> []

        let resultText =
            resultItem
            |> Option.map (fun source ->
                source.fullText.TryFind RecordField.Text
                |> Option.defaultValue (if source.id = item.id then itemText else source.text))

        let failure =
            problem
            |> Option.filter (String.IsNullOrWhiteSpace >> not)
            |> Option.filter (fun text ->
                resultText
                |> Option.forall (fun output -> not (output.Contains(text, StringComparison.Ordinal))))
            |> Option.map (fun text -> "**Failure**\n\n" + ToolPresentation.literal text)
            |> Option.toList

        let request =
            if target = "shell" then
                hostRequestText calls item |> Option.toList
            else
                []

        let approval =
            toolApproval calls item
            |> Option.map (fun approval ->
                TranscriptPresentation.approvalLabel approval
                + " ("
                + approval.reviewer
                + ")"
                + (if approval.rationale = "" then
                       ""
                   else
                       "\n" + ToolPresentation.literal approval.rationale))
            |> Option.toList

        (request @ approval @ failure @ result)
        |> List.filter (String.IsNullOrEmpty >> not)
        |> String.concat "\n\n"

    let private projectLabel
        (calls: Map<string, Galatea.Protocol.CallSnapshot>)
        (conversation: Conversation)
        (item: ClientItem)
        (kind: TranscriptKind)
        =
        if kind = TranscriptKind.Tool then
            let firstText (entry: ClientItem) =
                entry.parts
                |> List.tryPick (fun part ->
                    if part.kind = ContentPartKind.Text then
                        Some(part.text |> Option.defaultValue "")
                    else
                        None)

            let retainedResult =
                toolRecords calls conversation item
                |> List.filter (fun record -> record.kind = ItemKind.Observation)
                |> List.sortByDescending (fun record -> record.recordPosition |> Option.defaultValue 0L)
                |> List.tryHead
                |> Option.bind firstText
                |> Option.orElseWith (fun () -> firstText item)

            let label, target =
                match item.call |> Option.bind calls.TryFind with
                | Some call ->
                    TranscriptPresentation.toolLabel
                        call.target.name
                        call.arguments
                        (retainedResult |> Option.orElse call.result)
                        call.problem
                        item.state,
                    Some call.target.name
                | None ->
                    match item.tool with
                    | Some tool ->
                        TranscriptPresentation.toolLabel tool item.arguments retainedResult None item.state, Some tool
                    | None -> TranscriptPresentation.label item.label item.state, None

            TranscriptPresentation.withApproval (toolApproval calls item) label, target
        elif kind = TranscriptKind.Shell then
            let command = item.metadata |> Option.bind (ClientJson.optionalText "command")

            let outcome =
                item.metadata
                |> Option.bind (fun metadata ->
                    ClientJson.optionalText "problem" metadata
                    |> Option.orElseWith (fun () ->
                        if ClientJson.flag "interrupted" metadata then
                            Some "Interrupted"
                        else
                            ClientJson.field "exit_code" metadata
                            |> Option.bind (fun value ->
                                if value.ValueKind = JsonValueKind.Number then
                                    match value.TryGetInt32() with
                                    | true, code -> Some(sprintf "Exit %d" code)
                                    | _ -> None
                                else
                                    None)))

            let delivery =
                match item.state with
                | ItemState.Sharing -> Some "sharing"
                | ItemState.Unconfirmed -> Some "share unconfirmed"
                | ItemState.Shared -> Some "shared"
                | ItemState.LocalOnly -> Some "local only"
                | ItemState.NotShared -> Some "not shared"
                | _ -> None

            { parts =
                [ match TranscriptPresentation.summaryBadge item.state with
                  | Some badge -> yield StatusPart, badge
                  | None -> ()
                  yield ActionPart, "User shell"
                  match command with
                  | Some text -> yield SubjectPart, text
                  | None -> ()
                  let outcomes = Option.toList outcome @ Option.toList delivery @ shellWarnings item

                  if not outcomes.IsEmpty then
                      yield OutcomePart, String.concat " · " outcomes ] },
            None
        elif
            item.kind = ItemKind.User
            || item.kind = ItemKind.Assistant
            || item.kind = ItemKind.Reply
        then
            TranscriptSummary.plain "", None
        else
            TranscriptPresentation.label item.label item.state, None

    let private projectKind (item: ClientItem) =
        match item.kind with
        | ItemKind.Tool -> TranscriptKind.Tool
        | ItemKind.Shell -> TranscriptKind.Shell
        | ItemKind.Context when ClientItem.isShell item -> TranscriptKind.Shell
        | ItemKind.Reasoning -> TranscriptKind.Reasoning
        | ItemKind.Notice -> TranscriptKind.Notice
        | ItemKind.User -> TranscriptKind.UserMessage
        | ItemKind.Assistant
        | ItemKind.Reply -> TranscriptKind.AssistantMessage
        | _ -> TranscriptKind.Message

    let private projectEntry
        (calls: Map<string, Galatea.Protocol.CallSnapshot>)
        (conversation: Conversation)
        (item: ClientItem)
        =
        let itemText = item.text

        let kind = projectKind item

        let outcome = TranscriptPresentation.statePolicy item.state

        let problem = item.call |> Option.bind calls.TryFind |> Option.bind _.problem

        let label, target = projectLabel calls conversation item kind

        { id = item.id
          kind = kind
          summary = label.mapText safe
          text =
            let body =
                if kind = TranscriptKind.Tool then
                    toolText calls conversation item itemText (target |> Option.defaultValue "") problem
                elif kind = TranscriptKind.Shell then
                    shellOutput item
                elif not item.parts.IsEmpty then
                    ToolPresentation.readableParts (fun _ value -> value) item
                else
                    item.fullText.TryFind RecordField.Text |> Option.defaultValue itemText

            if kind = TranscriptKind.Tool then
                body
            else
                match item.availability with
                | Some ContentAvailability.Provisional -> body + "\n\nReceived text · verifying retained content."
                | Some ContentAvailability.Chunked when not (item.fullText.ContainsKey RecordField.Text) ->
                    body + "\n\nPreview · View retained content."
                | Some ContentAvailability.Unavailable -> body + "\n\nRetained content is unavailable."
                | _ -> body
          state = item.state
          target = target
          complete =
            if kind = TranscriptKind.Shell then
                item.state <> ItemState.Running
            else
                not outcome.active
          expanded = conversation.expanded.Contains item.id }

    let private revealEntry (conversation: Conversation) =
        conversation.reveal
        |> Option.bind (fun target ->
            conversation.items
            |> Map.toSeq
            |> Seq.map snd
            |> Seq.tryFind (fun item ->
                item.record = Some target.record
                && (target.entry |> Option.forall ((=) item.id)))
            |> Option.map _.id)

    let private orderedItems conversation = ConversationItems.ordered conversation

    let private projectLabelEntries calls conversation =
        orderedItems conversation
        |> List.map (fun item ->
            let kind = projectKind item
            let label, target = projectLabel calls conversation item kind

            { id = item.id
              kind = kind
              summary = label.mapText safe
              text = ""
              state = item.state
              target = target
              complete = not (TranscriptPresentation.statePolicy item.state).active
              expanded = conversation.expanded.Contains item.id })

    let private projectEntries calls conversation =
        orderedItems conversation |> List.map (projectEntry calls conversation)

    let private projectEntryById calls (conversation: Conversation) id =
        conversation.items.TryFind id |> Option.map (projectEntry calls conversation)

    let private cursorIsValid
        (lookup: string -> TranscriptEntry option)
        (lookupSummary: string -> TranscriptEntry option)
        (conversation: Conversation)
        (position: TranscriptPosition)
        =
        match position with
        | TranscriptPosition.Summary source ->
            lookupSummary source.entryId
            |> Option.map (fun entry -> (TranscriptLayout.summarySource entry).Length)
            |> Option.exists (fun length -> source.offset >= 0 && source.offset <= length)
        | TranscriptPosition.Text source ->
            let length =
                match conversation.items.TryFind source.entryId with
                | Some item when
                    (item.kind = ItemKind.User
                     || item.kind = ItemKind.Assistant
                     || item.kind = ItemKind.Reply)
                    && item.parts.IsEmpty
                    && item.fullText.IsEmpty
                    && item.availability <> Some ContentAvailability.Provisional
                    && item.availability <> Some ContentAvailability.Chunked
                    && item.availability <> Some ContentAvailability.Unavailable
                    ->
                    Some(ClientText.length item.textContent)
                | _ -> lookup source.entryId |> Option.map (fun entry -> entry.text.Length)

            length
            |> Option.exists (fun value -> source.offset >= 0 && source.offset <= value)

    /// Reconcile source changes when events are applied; rendering only projects this value.
    let private reconcile previous (preferences: ClientPreferences) columns lines (state: ClientSnapshot) =
        let conversation = ClientState.conversation state
        let layout = ClientComposer.layout columns lines state

        let hidden =
            state.workView = ClientWorkView.Settings
            || (state.panel
                |> Option.exists (fun panel ->
                    TerminalLayout.isBrowser panel.name || TerminalLayout.isWorkArea panel.name))
            || (conversation.readerVisible
                && layout.reader = ReaderLayout.Single
                && state.interaction.lastReadingRegion.TryFind state.selected
                   <> Some FocusRegion.Conversation)

        let sameContent =
            previous
            |> Option.exists (fun (old: ClientSnapshot) ->
                obj.ReferenceEquals(old.conversations, state.conversations)
                && obj.ReferenceEquals(old.calls, state.calls)
                && old.interaction.preferences.simpleSymbols = preferences.simpleSymbols)

        let changedCalls =
            lazy
                (let changed = System.Collections.Generic.HashSet<string>(StringComparer.Ordinal)

                 match previous with
                 | Some old when not (obj.ReferenceEquals(old.calls, state.calls)) ->
                     for KeyValue(id, call) in state.calls do
                         if old.calls.TryFind id <> Some call then
                             changed.Add id |> ignore

                     for KeyValue(id, _) in old.calls do
                         if not (state.calls.ContainsKey id) then
                             changed.Add id |> ignore
                 | _ -> ()

                 changed)

        let affectedByCalls items =
            if changedCalls.Value.Count = 0 then
                false
            else
                let referenced =
                    callReferences.GetValue(
                        items,
                        fun entries ->
                            let ids = System.Collections.Generic.HashSet<string>(StringComparer.Ordinal)

                            for KeyValue(_, item) in entries do
                                item.call |> Option.iter (fun id -> ids.Add id |> ignore)

                            ids
                    )

                changedCalls.Value |> Seq.exists referenced.Contains

        let sourceChanged target (conversation: Conversation) =
            let hasSource =
                not conversation.items.IsEmpty || not conversation.toolDetails.IsEmpty

            match previous with
            | None -> hasSource
            | Some old ->
                match old.conversations.TryFind target with
                | None -> hasSource
                | Some prior ->
                    not (obj.ReferenceEquals(prior.items, conversation.items))
                    || not (obj.ReferenceEquals(prior.displayOrder, conversation.displayOrder))
                    || not (obj.ReferenceEquals(prior.toolDetails, conversation.toolDetails))
                    || affectedByCalls conversation.items

        let readers, unread =
            if sameContent then
                state.interaction.readers,
                (if hidden then
                     state.interaction.unreadConversations
                 else
                     state.interaction.unreadConversations.Remove state.selected)
            else
                ((state.interaction.readers, state.interaction.unreadConversations), state.conversations |> Map.toList)
                ||> List.fold (fun (readers, unread) (target, conversation) ->
                    let before =
                        readers.TryFind(ReaderKey.Conversation target)
                        |> Option.defaultWith (fun () -> TranscriptState())
                        |> fun reader -> reader.SetSimpleSymbols(preferences.simpleSymbols)

                    let unchanged =
                        previous
                        |> Option.exists (fun (old: ClientSnapshot) ->
                            old.interaction.preferences.simpleSymbols = preferences.simpleSymbols
                            && not (affectedByCalls conversation.items)
                            && (old.conversations.TryFind target
                                |> Option.exists (fun prior ->
                                    obj.ReferenceEquals(prior.items, conversation.items)
                                    && obj.ReferenceEquals(prior.displayOrder, conversation.displayOrder)
                                    && obj.ReferenceEquals(prior.toolDetails, conversation.toolDetails)
                                    && prior.expanded = conversation.expanded
                                    && prior.reveal = conversation.reveal)))

                    // Capture only projection inputs, not the client snapshot
                    // containing the previous reader and its pending projection.
                    let calls = state.calls
                    let entries = lazy (projectEntries calls conversation)

                    let projectedSummaries =
                        lazy
                            (projectLabelEntries calls conversation
                             |> List.map (fun entry -> entry.id, entry)
                             |> Map.ofList)

                    let lookupSummary id = projectedSummaries.Value.TryFind id

                    let lookedUp =
                        System.Collections.Generic.Dictionary<string, TranscriptEntry option>()

                    let lookup id =
                        match lookedUp.TryGetValue id with
                        | true, entry -> entry
                        | _ ->
                            let entry = projectEntryById calls conversation id
                            lookedUp.Add(id, entry)
                            entry

                    let validCursor position =
                        cursorIsValid lookup lookupSummary conversation position

                    let priorItems =
                        previous
                        |> Option.bind (fun old -> old.conversations.TryFind target)
                        |> Option.map _.items

                    let sourceChange id =
                        let previousItem = priorItems |> Option.bind (Map.tryFind id)

                        match previousItem, conversation.items.TryFind id with
                        | Some before, Some after when
                            before.kind = after.kind
                            && (after.kind = ItemKind.User || after.kind = ItemKind.Assistant)
                            && before.parts.IsEmpty
                            && after.parts.IsEmpty
                            && before.availability = after.availability
                            ->
                            match ClientText.tryAppended before.textContent after.textContent with
                            | Some "" -> TranscriptSourceChange.Unchanged
                            | Some suffix ->
                                TranscriptSourceChange.Append(ClientText.length before.textContent, suffix)
                            | None -> TranscriptSourceChange.Unknown
                        | _ -> TranscriptSourceChange.Unknown

                    let unread =
                        if target = state.selected && not hidden then
                            unread.Remove target
                        elif sourceChanged target conversation then
                            unread.Add target
                        else
                            unread

                    let next =
                        if unchanged then
                            before
                        else
                            before.SetEntriesDeferred(
                                entries,
                                lookup = lookup,
                                summaryLookup = lookupSummary,
                                validCursor = validCursor,
                                sourceChange = sourceChange
                            )

                    let next =
                        match revealEntry conversation with
                        | Some id when
                            conversation.historyRequest.IsNone
                            && next.Entries |> List.exists (fun entry -> entry.id = id)
                            ->
                            next.Reveal id
                        | _ -> next

                    let next =
                        match revealEntry conversation, state.interaction.searchReturn with
                        | Some id, Some(owner, panel, _, _) when
                            owner = target
                            && owner = state.selected
                            && (state.panels.TryFind panel
                                |> Option.exists (fun panel -> panel.name = PanelKind.Search))
                            ->
                            let query =
                                state.panels.TryFind panel
                                |> Option.map (fun page -> page.view.queryText)
                                |> Option.filter (String.IsNullOrEmpty >> not)

                            match
                                query
                                |> Option.bind (fun value ->
                                    next.Entries
                                    |> List.tryFind (fun entry -> entry.id = id)
                                    |> Option.bind (fun entry ->
                                        let start = entry.text.IndexOf(value, StringComparison.Ordinal)

                                        if start < 0 then
                                            None
                                        else
                                            Some(entry.id, start, start + value.Length)))
                            with
                            | Some(entryId, start, finish) ->
                                next
                                    .BeginSelection({ entryId = entryId; offset = start })
                                    .ExtendSelection({ entryId = entryId; offset = finish })
                            | None -> next
                        | _ -> next

                    readers.Add(ReaderKey.Conversation target, next), unread)

        let conversations =
            if sameContent then
                state.conversations
            else
                state.conversations
                |> Map.map (fun target conversation ->
                    match revealEntry conversation, readers.TryFind(ReaderKey.Conversation target) with
                    | Some id, Some reader when
                        conversation.historyRequest.IsNone
                        && reader.Entries |> List.exists (fun entry -> entry.id = id)
                        ->
                        { conversation with reveal = None }
                    | _ -> conversation)

        let next =
            { state with
                conversations = conversations
                interaction =
                    { state.interaction with
                        readers = readers
                        unreadConversations = unread } }

        if
            sameContent
            && (previous
                |> Option.exists (fun old -> obj.ReferenceEquals(old.panelModels, state.panelModels)))
        then
            next
        else
            TerminalPanelState.reconcileReaders next

    let reconcileInteraction (preferences: ClientPreferences) columns lines (state: ClientSnapshot) =
        reconcile None preferences columns lines state

    let reconcileChanged previous columns lines state =
        reconcile (Some previous) state.interaction.preferences columns lines state

    /// Actual arranged canvas bounds are a preparation input, never reading state.
    let internal prepareReaderLayouts (bounds: string -> Rect option) (state: ClientSnapshot) =
        let conversationKey = ReaderKey.Conversation state.selected

        let simpleSymbols = state.interaction.preferences.simpleSymbols

        let readers =
            (state.interaction.readers, state.interaction.readers |> Map.toList)
            ||> List.fold (fun readers (key, reader) ->
                let canvas =
                    if key = conversationKey then
                        Some "conversation"
                    else
                        match key with
                        | ReaderKey.Panel(owner, panel, slot) when owner = state.selected ->
                            Some(
                                panel.key
                                + (slot |> Option.map (fun slot -> ":" + slot.key) |> Option.defaultValue "")
                                + ":display"
                            )
                        | _ -> None

                match canvas |> Option.bind bounds with
                | Some viewport ->
                    let prepared =
                        reader.SetSimpleSymbols(simpleSymbols).Layout(viewport.Width, viewport.Height)

                    if obj.ReferenceEquals(reader, prepared) then
                        readers
                    else
                        readers.Add(key, prepared)
                | None -> readers)

        if obj.ReferenceEquals(readers, state.interaction.readers) then
            state
        else
            { state with
                interaction =
                    { state.interaction with
                        readers = readers } }
