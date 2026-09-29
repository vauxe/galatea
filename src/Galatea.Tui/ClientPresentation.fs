namespace Galatea.Tui

open System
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

    let private shellOutput (item: ClientItem) =
        match item.metadata with
        | Some metadata when
            item.kind = "context"
            && (ClientJson.field "output_offset" metadata |> Option.isSome)
            && (ClientJson.field "output_length" metadata |> Option.isSome)
            ->
            let offset = ClientJson.number "output_offset" metadata
            let length = ClientJson.number "output_length" metadata
            let value = item.fullText.TryFind "text" |> Option.defaultValue item.text

            if
                offset >= 0L
                && length >= 0L
                && offset <= int64 value.Length
                && length <= int64 value.Length - offset
            then
                value.Substring(int offset, int length)
            else
                "Output preview unavailable · View output."
        | _ -> item.fullText.TryFind "text" |> Option.defaultValue item.text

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
        let exactText = item.fullText.TryFind "text"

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
            | Some "chunked" when exactText.IsNone -> [ "Partial output · retained text is longer than this preview." ]
            | Some "provisional" -> [ "Received text · verifying retained content." ]
            | Some "unavailable" -> [ "Retained content is unavailable." ]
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

    let private toolText calls conversation item itemText target problem =
        let projection =
            ToolPresentation.detailProjection target item (toolRecords calls conversation item)

        let latestAttempt =
            projection.records
            |> List.filter (fun record -> record.kind = "attempt")
            |> List.tryLast

        let resultItem =
            latestAttempt
            |> Option.orElseWith (fun () ->
                if itemText <> "" && item.arguments <> Some itemText then
                    Some item
                else
                    None)

        let resultState =
            latestAttempt
            |> Option.map _.state
            |> Option.orElseWith (fun () ->
                if
                    item.state = ""
                    || item.state = "complete"
                    || item.state = "returned"
                    || item.state = "settled"
                then
                    None
                else
                    Some item.state)

        let result =
            let noOutput =
                match resultState with
                | Some state when state = "running" || state = "streaming" -> "No output is available yet."
                | Some state when state = "failed" || state = "blocked" -> "The attempt failed without retained output."
                | Some state when state = "waiting" || state = "unknown" || state = "indeterminate" ->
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
                source.fullText.TryFind "text"
                |> Option.defaultValue (if source.id = item.id then itemText else source.text))

        let failure =
            problem
            |> Option.filter (String.IsNullOrWhiteSpace >> not)
            |> Option.filter (fun text ->
                resultText
                |> Option.forall (fun output -> not (output.Contains(text, StringComparison.Ordinal))))
            |> Option.map (fun text -> "**Failure**\n\n" + ToolPresentation.literal text)
            |> Option.toList

        (failure @ result)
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
                    if ClientJson.text "kind" part = "text" then
                        Some(ClientJson.text "text" part)
                    else
                        None)

            let retainedResult =
                toolRecords calls conversation item
                |> List.filter (fun record -> record.kind = "attempt")
                |> List.sortByDescending (fun record -> record.recordPosition |> Option.defaultValue 0L)
                |> List.tryHead
                |> Option.bind firstText
                |> Option.orElseWith (fun () -> firstText item)

            match item.call |> Option.bind calls.TryFind with
            | Some call ->
                TranscriptPresentation.toolLabel
                    call.target
                    call.arguments
                    (retainedResult |> Option.orElse call.result)
                    call.problem
                    item.state,
                Some call.target
            | None ->
                TranscriptPresentation.toolLabel item.label item.arguments retainedResult None item.state,
                Some item.label
        elif kind = TranscriptKind.Shell then
            (item.label :: shellWarnings item) |> String.concat " · ", None
        elif item.kind = "user" || item.kind = "assistant" || item.kind = "reply" then
            "", None
        else
            TranscriptPresentation.label item.label item.state, None

    let private projectKind (item: ClientItem) =
        match item.kind with
        | "tool" -> TranscriptKind.Tool
        | "shell" -> TranscriptKind.Shell
        | "context" when
            item.metadata
            |> Option.exists (fun metadata -> ClientJson.field "output_offset" metadata |> Option.isSome)
            ->
            TranscriptKind.Shell
        | "reasoning" -> TranscriptKind.Reasoning
        | "notice" -> TranscriptKind.Notice
        | "user" -> TranscriptKind.UserMessage
        | "assistant"
        | "reply" -> TranscriptKind.AssistantMessage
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
          label = safe label
          text =
            let body =
                if kind = TranscriptKind.Tool then
                    toolText calls conversation item itemText (target |> Option.defaultValue item.label) problem
                elif kind = TranscriptKind.Shell then
                    shellOutput item
                elif not item.parts.IsEmpty then
                    ToolPresentation.readableParts (fun _ value -> value) item
                else
                    item.fullText.TryFind "text" |> Option.defaultValue itemText

            if kind = TranscriptKind.Tool then
                body
            else
                match item.availability with
                | Some "provisional" -> body + "\n\nReceived text · verifying retained content."
                | Some "chunked" when not (item.fullText.ContainsKey "text") ->
                    body + "\n\nPreview · View retained content."
                | Some "unavailable" -> body + "\n\nRetained content is unavailable."
                | _ -> body
          state = item.state
          target = target
          complete =
            if kind = TranscriptKind.Shell then
                item.state <> "running"
            else
                not outcome.active
          expanded = conversation.expanded.Contains item.id }

    let private orderedItems conversation = ConversationItems.ordered conversation

    let private projectLabelEntries calls conversation =
        orderedItems conversation
        |> List.map (fun item ->
            let kind = projectKind item
            let label, target = projectLabel calls conversation item kind

            { id = item.id
              kind = kind
              label = safe label
              text = ""
              state = item.state
              target = target
              complete = not (TranscriptPresentation.statePolicy item.state).active
              expanded = conversation.expanded.Contains item.id })

    let private projectEntries calls conversation =
        orderedItems conversation |> List.map (projectEntry calls conversation)

    let private projectEntryById calls conversation id =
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
                    (item.kind = "user" || item.kind = "assistant" || item.kind = "reply")
                    && item.parts.IsEmpty
                    && item.fullText.IsEmpty
                    && item.availability <> Some "provisional"
                    && item.availability <> Some "chunked"
                    && item.availability <> Some "unavailable"
                    ->
                    Some(ClientText.length item.textContent)
                | _ -> lookup source.entryId |> Option.map (fun entry -> entry.text.Length)

            length
            |> Option.exists (fun value -> source.offset >= 0 && source.offset <= value)

    /// Reconcile source changes when events are applied; rendering only projects this value.
    let private reconcile previous (preferences: ClientPreferences) columns lines (state: ClientState) =
        let conversation = ClientState.conversation state
        let key = state.selected + (if conversation.shellMode then ":shell" else ":message")

        let editor =
            state.interaction.editors.TryFind key
            |> Option.defaultWith (fun () -> TextEditor())

        let draftRows =
            (EditorLayout.rows editor.Text (max 1 (columns - 4)) true).Length |> min 6

        let selectedReader =
            state.interaction.readers.TryFind state.selected
            |> Option.defaultWith (fun () -> TranscriptState())

        let welcoming =
            conversation.session.IsNone
            && conversation.items.IsEmpty
            && not conversation.shellMode

        let jump = not welcoming && not selectedReader.Follow

        let layout =
            TerminalLayout.calculate
                columns
                lines
                draftRows
                state.notice.IsSome
                (not conversation.references.IsEmpty)
                conversation.shellMode
                jump

        let hidden =
            state.workView = ClientWorkView.Settings
            || (state.panel
                |> Option.exists (fun panel ->
                    TerminalLayout.isBrowser panel.name || TerminalLayout.isWorkArea panel.name))
            || (conversation.readerVisible
                && layout.reader = ReaderLayout.Single
                && state.interaction.lastReadingRegion.TryFind state.selected
                   <> Some "conversation")

        let sameContent =
            previous
            |> Option.exists (fun (old: ClientState) ->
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

        let sourceChanged target conversation =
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
                        readers.TryFind target
                        |> Option.defaultWith (fun () -> TranscriptState())
                        |> fun reader -> reader.SetSimpleSymbols(preferences.simpleSymbols)

                    let unchanged =
                        previous
                        |> Option.exists (fun (old: ClientState) ->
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
                            && (after.kind = "user" || after.kind = "assistant")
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
                        match conversation.reveal with
                        | Some id when
                            conversation.historyRequest.IsNone
                            && next.Entries |> List.exists (fun entry -> entry.id = id)
                            ->
                            next.Reveal id
                        | _ -> next

                    let next =
                        match conversation.reveal, state.interaction.searchReturn with
                        | Some id, Some(owner, panel, _, _) when
                            owner = target && owner = state.selected && panel.name = "search"
                            ->
                            let query =
                                state.panelModels.TryFind owner
                                |> Option.map _.queryText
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

                    readers.Add(target, next), unread)

        let sendHint =
            ClientPreferences.bindingsFor preferences "composer.send"
            |> List.tryHead
            |> Option.map (fun key -> key + " to send.")
            |> Option.defaultValue ""

        let welcome =
            readers.TryFind "welcome"
            |> Option.defaultWith (fun () -> TranscriptState())
            |> fun reader -> reader.SetSimpleSymbols(preferences.simpleSymbols)

        let welcome =
            welcome.SetEntries
                [ { id = "welcome"
                    kind = TranscriptKind.Notice
                    label = ""
                    text = "# Galatea\n\nDescribe what you want to do.\n" + sendHint + " / for commands."
                    state = "complete"
                    target = None
                    complete = true
                    expanded = true } ]

        let conversations =
            if sameContent then
                state.conversations
            else
                state.conversations
                |> Map.map (fun target conversation ->
                    match conversation.reveal, readers.TryFind target with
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
                        readers = readers.Add("welcome", welcome)
                        unreadConversations = unread } }

        if
            sameContent
            && (previous
                |> Option.exists (fun old -> obj.ReferenceEquals(old.panelModels, state.panelModels)))
        then
            next
        else
            TerminalPanelState.reconcileReaders next

    let reconcileInteraction (preferences: ClientPreferences) columns lines (state: ClientState) =
        reconcile None preferences columns lines state

    let reconcileChanged previous columns lines state =
        reconcile (Some previous) state.interaction.preferences columns lines state

    /// Actual arranged canvas bounds are a preparation input, never reading state.
    let internal prepareReaderLayouts (bounds: string -> Rect option) (state: ClientState) =
        let conversation = ClientState.conversation state

        let welcoming =
            conversation.session.IsNone
            && conversation.items.IsEmpty
            && not conversation.shellMode

        let conversationKey = if welcoming then "welcome" else state.selected
        let prefix = state.selected + ":"
        let simpleSymbols = state.interaction.preferences.simpleSymbols

        let readers =
            (state.interaction.readers, state.interaction.readers |> Map.toList)
            ||> List.fold (fun readers (key, reader) ->
                let canvas =
                    if key = conversationKey then
                        Some "conversation"
                    elif key.StartsWith(prefix, StringComparison.Ordinal) then
                        Some(key.Substring(prefix.Length) + ":display")
                    else
                        None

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
