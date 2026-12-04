namespace Galatea.Tui

open Galatea.Protocol

open System
open System.Runtime.CompilerServices
open Galatea.Terminal

/// Pure transcript projection and layout preparation, separate from host resources.
module ClientPresentation =
    let private safe = DisplayText.sanitize true None

    let private shellOutput =
        ClientItem.displayText "Output preview unavailable · View output."

    let private toolOutput expanded text (item: ClientItem) =
        let exactText = item.fullText.TryFind RecordField.Text

        let body =
            if not item.parts.IsEmpty then
                ToolPresentation.readableParts
                    (fun index value ->
                        if index = 0 then
                            ToolPresentation.readable value
                        else
                            ToolPresentation.literal value)
                    item
            else
                match exactText with
                | Some value -> ToolPresentation.readable value
                | None when text <> "" && (expanded || item.arguments <> Some text) -> ToolPresentation.readable text
                | None -> ""

        let availability =
            match item.availability with
            | Some ContentAvailability.Chunked when exactText.IsNone -> [ "Partial output · more is available." ]
            | _ -> []

        body :: availability
        |> List.filter (String.IsNullOrEmpty >> not)
        |> String.concat "\n\n"

    let private awaitingApproval (item: ClientItem) =
        item.metadata |> Option.exists _.awaiting_approval

    let private toolText expanded (item: ClientItem) (itemText: string) =
        let hasOutput = itemText <> "" && (expanded || item.arguments <> Some itemText)

        let noOutput =
            match item.state with
            | ItemState.Running
            | ItemState.Streaming -> "No output is available yet."
            | ItemState.Failed
            | ItemState.Blocked -> "The action failed without saving any output."
            | ItemState.Unknown -> "No output is available yet; the outcome remains unresolved."
            | _ -> "No output was saved."

        let result =
            if hasOutput then
                let body = toolOutput expanded itemText item
                Some(if body = "" then noOutput else body)
            else
                match item.state with
                | ItemState.None
                | ItemState.Complete
                | ItemState.Returned when not expanded -> None
                | _ -> Some noOutput

        [
            if expanded then
                yield! ToolPresentation.argumentsText item |> Option.toList
            if awaitingApproval item then
                TranscriptPresentation.awaitingApproval
            yield! Option.toList result
            yield! Option.toList (ToolPresentation.diffText item)
        ]
        |> List.filter (String.IsNullOrEmpty >> not)
        |> String.concat "\n\n"

    let private projectLabel (item: ClientItem) (kind: TranscriptKind) =
        if kind = TranscriptKind.Tool then
            let label =
                match item.tool with
                | Some tool -> TranscriptPresentation.toolSummary tool item.summary item.state
                | None -> TranscriptPresentation.label item.label item.state

            let label =
                match item.diff with
                | None -> label
                | Some diff ->
                    let text = item.fullText.TryFind RecordField.Diff |> Option.defaultValue diff.text
                    let lines = text.Split '\n'

                    let added =
                        lines
                        |> Array.filter (fun line ->
                            line.StartsWith('+') && not (line.StartsWith("+++", StringComparison.Ordinal)))
                        |> Array.length

                    let removed =
                        lines
                        |> Array.filter (fun line ->
                            line.StartsWith('-') && not (line.StartsWith("---", StringComparison.Ordinal)))
                        |> Array.length

                    {
                        parts =
                            (label.parts |> List.filter (fun (role, _) -> role <> OutcomePart))
                            @ [
                                OutcomePart,
                                System.String.Format(
                                    System.Globalization.CultureInfo.InvariantCulture,
                                    "+{0,4} −{1,4}{2}",
                                    (added),
                                    (removed),
                                    ((if diff.complete then "" else " (partial)"))
                                )
                            ]
                    }

            TranscriptPresentation.withApproval (awaitingApproval item) label
        elif kind = TranscriptKind.Compacted then
            match item.recordPosition with
            | Some position -> TranscriptSummary.plain $"Context compacted · through #%d{position}"
            | None ->
                if String.IsNullOrWhiteSpace item.label then
                    TranscriptSummary.plain "Context compacted"
                else
                    TranscriptPresentation.label item.label item.state
        elif kind = TranscriptKind.Shell then
            let command, outcome, warnings =
                match item.metadata |> Option.bind _.shell with
                | Some(ShellMetadata.Running command) -> Some command, None, []
                | Some(ShellMetadata.Completed capture) -> Some capture.command, capture.outcome, capture.warnings
                | _ -> None, None, []

            let delivery =
                match item.state with
                | ItemState.Sharing -> Some "sharing"
                | ItemState.Unconfirmed -> Some "share unconfirmed"
                | ItemState.Shared -> Some "shared"
                | ItemState.LocalOnly -> Some "local only"
                | ItemState.NotShared -> Some "not shared"
                | _ -> None

            {
                parts =
                    [
                        match TranscriptPresentation.summaryBadge item.state with
                        | Some badge -> yield StatusPart, badge
                        | None -> ()
                        yield ActionPart, "User shell"
                        match command with
                        | Some text -> yield SubjectPart, text
                        | None -> ()
                        let outcomes = Option.toList outcome @ Option.toList delivery @ warnings

                        if not outcomes.IsEmpty then
                            yield OutcomePart, String.concat " · " outcomes
                    ]
            }
        elif item.kind = ItemKind.Assistant && item.state = ItemState.Interrupted then
            TranscriptSummary.plain item.label
        elif item.kind = ItemKind.User || item.kind = ItemKind.Assistant then
            TranscriptSummary.plain ""
        else
            TranscriptPresentation.label item.label item.state

    let private projectKind (item: ClientItem) =
        match item.kind with
        | ItemKind.Tool -> TranscriptKind.Tool
        | ItemKind.Shell -> TranscriptKind.Shell
        | ItemKind.Context when ClientItem.isShell item -> TranscriptKind.Shell
        | ItemKind.Summary -> TranscriptKind.Compacted
        | ItemKind.Reasoning -> TranscriptKind.Reasoning
        | ItemKind.Notice -> TranscriptKind.Notice
        | ItemKind.User -> TranscriptKind.UserMessage
        | ItemKind.Assistant -> TranscriptKind.AssistantMessage
        | _ -> TranscriptKind.Message

    let private createEntry expanded (item: ClientItem) =
        let itemText = item.text

        let kind = projectKind item

        let outcome = TranscriptPresentation.statePolicy item.state

        let label = projectLabel item kind

        {
            id = item.id
            kind = kind
            summary =
                (if expanded && kind = TranscriptKind.Tool then
                     { label with
                         parts =
                             label.parts
                             |> List.filter (fun (role, _) -> role <> SubjectPart && role <> OutcomePart)
                     }
                 else
                     label)
                    .mapText
                    safe
            text =
                if kind = TranscriptKind.Tool then
                    toolText expanded item itemText
                elif kind = TranscriptKind.Shell then
                    shellOutput item
                elif not item.parts.IsEmpty then
                    if
                        kind = TranscriptKind.AssistantMessage
                        && item.availability <> Some ContentAvailability.Exact
                        && (item.parts
                            |> List.forall (function
                                | HistoryPart.Text _ -> true
                                | _ -> false))
                        && itemText.Length > (RecordProjection.textOf item.parts).Length
                    then
                        itemText
                    else
                        ToolPresentation.readableParts (fun _ value -> value) item
                else
                    item.fullText.TryFind(ClientItem.textField item) |> Option.defaultValue itemText
            readFailed = item.availability = Some ContentAvailability.ReadFailed
            state = item.state
            complete =
                if kind = TranscriptKind.Shell then
                    item.state <> ItemState.Running
                else
                    not outcome.active
            expanded = expanded
        }

    let private entryCache =
        ConditionalWeakTable<ClientItem, Lazy<TranscriptEntry> * Lazy<TranscriptEntry>>()

    let private projectEntry (conversation: ConversationState) (item: ClientItem) =
        let collapsed, expanded =
            entryCache.GetValue(item, fun source -> lazy (createEntry false source), lazy (createEntry true source))

        if conversation.expanded.Contains item.id then
            expanded.Value
        else
            collapsed.Value

    let private revealEntry (conversation: ConversationState) =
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

    let private projectItems selected (project: ClientItem -> TranscriptEntry) (conversation: ConversationState) =
        let revealed = revealEntry conversation

        let exploration (item: ClientItem) =
            item.kind = ItemKind.Tool
            && (item.toolIdentity = Some ToolIdentity.ReadFile
                || item.toolIdentity = Some ToolIdentity.LoadSkill)
            && (item.state = ItemState.Complete || item.state = ItemState.Returned)
            && not (conversation.expanded.Contains item.id)
            && not (Set.contains item.id selected)
            && (revealed <> Some item.id)

        let rec collect collected =
            function
            | first :: rest when exploration first ->
                let group = rest |> List.takeWhile exploration
                let remaining = rest |> List.skip group.Length

                if group.IsEmpty then
                    collect (project first :: collected) rest
                else
                    let items = first :: group
                    let entries = items |> List.map project

                    let reads =
                        items
                        |> List.filter (fun item -> item.toolIdentity = Some ToolIdentity.ReadFile)

                    let files =
                        reads
                        |> List.distinctBy (fun item ->
                            item.summary |> Option.bind _.subject |> Option.defaultValue item.id)
                        |> List.length

                    let skills = items.Length - reads.Length

                    let subject =
                        first.summary |> Option.bind _.subject |> Option.defaultValue first.label

                    let basename = System.IO.Path.GetFileName subject |> safe
                    let id = "exploration:" + first.id

                    let action =
                        [
                            if not reads.IsEmpty then
                                System.String.Format(
                                    System.Globalization.CultureInfo.InvariantCulture,
                                    "read {0} {1}",
                                    (files),
                                    ((if files = 1 then "file" else "files"))
                                )
                            if skills > 0 then
                                System.String.Format(
                                    System.Globalization.CultureInfo.InvariantCulture,
                                    "load {0} {1}",
                                    (skills),
                                    ((if skills = 1 then "skill" else "skills"))
                                )
                        ]
                        |> String.concat " · "

                    let groupEntry =
                        {
                            id = id
                            kind = TranscriptKind.Tool
                            summary =
                                {
                                    parts =
                                        [
                                            StatusPart, "✓"
                                            ActionPart, action
                                            SubjectPart, $"({basename}, +{group.Length})"
                                        ]
                                }
                            text =
                                entries
                                |> List.map (fun entry -> entry.label + "\n\n" + entry.text)
                                |> String.concat "\n\n"
                            readFailed = false
                            state = ItemState.Complete
                            complete = true
                            expanded = conversation.expanded.Contains id
                        }

                    collect (groupEntry :: collected) remaining
            | item :: rest -> collect (project item :: collected) rest
            | [] -> List.rev collected

        orderedItems conversation |> collect []

    let private projectLabelEntries selected (conversation: ConversationState) =
        projectItems
            selected
            (fun item ->
                let kind = projectKind item

                {
                    id = item.id
                    kind = kind
                    summary = (projectLabel item kind).mapText safe
                    text = ""
                    readFailed = false
                    state = item.state
                    complete = not (TranscriptPresentation.statePolicy item.state).active
                    expanded = conversation.expanded.Contains item.id
                })
            conversation

    let private projectEntries selected conversation =
        projectItems selected (projectEntry conversation) conversation

    let private plainBody (item: ClientItem) =
        (item.kind = ItemKind.User
         || item.kind = ItemKind.Assistant
         || item.kind = ItemKind.Reasoning)
        && item.parts.IsEmpty
        && item.fullText.IsEmpty
        && not (ClientItem.needsTextRead item)

    let private cursorIsValid
        (lookup: string -> TranscriptEntry option)
        (lookupSummary: string -> TranscriptEntry option)
        (conversation: ConversationState)
        (position: TranscriptPosition)
        =
        match position with
        | TranscriptPosition.Summary source ->
            lookupSummary source.entryId
            |> Option.map (fun entry -> (TranscriptSummaryLayout.summarySource entry).Length)
            |> Option.exists (fun length -> source.offset >= 0 && source.offset <= length)
        | TranscriptPosition.Text source ->
            let length =
                match conversation.items.TryFind source.entryId with
                | Some item when plainBody item -> Some(ClientText.length item.textContent)
                | _ -> lookup source.entryId |> Option.map (fun entry -> entry.text.Length)

            length
            |> Option.exists (fun value -> source.offset >= 0 && source.offset <= value)

    let private projectReader
        (prior: ConversationState option)
        (conversation: ConversationState)
        (before: TranscriptState)
        =
        // Capture only projection inputs, not the client snapshot
        // containing the previous reader and its pending projection.
        let selected = before.SelectedEntryIds
        let entries = lazy (projectEntries selected conversation)

        let projectedSummaries =
            lazy
                (projectLabelEntries selected conversation
                 |> List.map (fun entry -> entry.id, entry)
                 |> Map.ofList)

        let lookupSummary id = projectedSummaries.Value.TryFind id

        let lookedUp =
            System.Collections.Generic.Dictionary<string, TranscriptEntry option>()

        let lookup id =
            match lookedUp.TryGetValue id with
            | true, entry -> entry
            | _ ->
                let entry =
                    match conversation.items.TryFind id with
                    | Some item -> Some(projectEntry conversation item)
                    | None -> entries.Value |> List.tryFind (fun entry -> entry.id = id)

                lookedUp.Add(id, entry)
                entry

        let validCursor position =
            cursorIsValid lookup lookupSummary conversation position

        let tryAppend id source =
            match prior |> Option.bind (fun view -> view.items.TryFind id), conversation.items.TryFind id with
            | Some old, Some next when plainBody old && plainBody next && ClientText.sameSource source old.textContent ->
                ClientText.tryAppended old.textContent next.textContent
                |> Option.map (fun suffix -> next.textContent, suffix)
            | _ -> None

        before.SetEntriesDeferred(
            entries,
            lookup = lookup,
            summaryLookup = lookupSummary,
            validCursor = validCursor,
            tryAppend = tryAppend
        )

    let private revealSearchMatch (state: ClientSnapshot) target conversation (next: TranscriptState) =
        match revealEntry conversation, FocusReturns.search state.interaction.focusReturns with
        | Some id, Some returning when returning.target = target && returning.target = state.selected ->
            let query =
                state.coveredPanels
                |> List.tryHead
                |> Option.bind (fun (panel, _) ->
                    match panel.state with
                    | PanelPage.Search local -> Some local.query.Text
                    | _ -> None)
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

    let private presentConversation
        previous
        (state: ClientSnapshot)
        (readers: Map<ReaderKey, TranscriptState>)
        (target, conversation: ConversationState)
        =
        let before =
            readers.TryFind(ReaderKey.Conversation target)
            |> Option.defaultWith (fun () -> TranscriptState())

        let prior =
            previous
            |> Option.bind (fun (old: ClientSnapshot) -> old.conversations.TryFind target)

        let sourceChanged =
            match prior with
            | None -> not conversation.items.IsEmpty
            | Some prior ->
                not (obj.ReferenceEquals(prior.items, conversation.items))
                || not (obj.ReferenceEquals(prior.displayOrder, conversation.displayOrder))

        let unchanged =
            not sourceChanged
            && (prior
                |> Option.exists (fun prior ->
                    prior.expanded = conversation.expanded && prior.reveal = conversation.reveal))

        let next =
            if unchanged then
                before
            else
                projectReader prior conversation before

        let next =
            match revealEntry conversation with
            | Some id when
                conversation.historyRequest.IsNone
                && next.Entries |> List.exists (fun entry -> entry.id = id)
                ->
                next.Reveal id
            | _ -> next

        let next = revealSearchMatch state target conversation next

        let readers =
            match readers.TryFind(ReaderKey.Conversation target) with
            | Some current when obj.ReferenceEquals(current, next) -> readers
            | _ -> readers.Add(ReaderKey.Conversation target, next)

        readers

    let private projectGroupReader prior view (reader: TranscriptState) =
        let lookup = ClientGroups.tryEntry view true
        let summaryLookup = ClientGroups.tryEntry view false

        let validCursor (position: TranscriptPosition) =
            match position with
            | TranscriptPosition.Text source ->
                let length =
                    match ClientGroups.tryStream view source.entryId with
                    | Some stream -> Some(ClientText.length stream.text)
                    | None -> lookup source.entryId |> Option.map (fun entry -> entry.text.Length)

                length
                |> Option.exists (fun size -> source.offset >= 0 && source.offset <= size)
            | TranscriptPosition.Summary source ->
                summaryLookup source.entryId
                |> Option.exists (fun entry ->
                    let summary = TranscriptSummaryLayout.summarySource entry
                    summary <> "" && source.offset >= 0 && source.offset <= summary.Length)

        let tryAppend id source =
            match prior |> Option.bind (fun old -> ClientGroups.tryStream old id), ClientGroups.tryStream view id with
            | Some old, Some next when ClientText.sameSource source old.text ->
                ClientText.tryAppended old.text next.text
                |> Option.map (fun suffix -> next.text, suffix)
            | _ -> None

        reader.SetEntriesDeferred(
            lazy (ClientGroups.entries view),
            lookup = lookup,
            summaryLookup = summaryLookup,
            validCursor = validCursor,
            tryAppend = tryAppend
        )

    /// Consume the targets reported by conversation owners in this transition.
    let present targets previous (state: ClientSnapshot) =
        let state = ClientState.syncRewindPreview state

        let readers, conversations =
            ((state.interaction.readers, state.conversations), targets)
            ||> Set.fold (fun (readers, conversations) target ->
                match conversations.TryFind target with
                | None -> readers, conversations
                | Some conversation ->
                    let readers = presentConversation previous state readers (target, conversation)

                    let reveal =
                        match revealEntry conversation, readers.TryFind(ReaderKey.Conversation target) with
                        | Some id, Some reader when
                            conversation.historyRequest.IsNone
                            && reader.Entries |> List.exists (fun entry -> entry.id = id)
                            ->
                            None
                        | _ -> conversation.reveal

                    let conversations =
                        if reveal = conversation.reveal then
                            conversations
                        else
                            conversations.Add(target, { conversation with reveal = reveal })

                    readers, conversations)

        let readers =
            match state.activeGroup with
            | Some view ->
                let key = ReaderKey.Group view.snapshot.group_id

                let old =
                    previous
                    |> Option.bind (fun earlier -> earlier.groups.TryFind view.snapshot.group_id)

                let changed =
                    (previous |> Option.forall (fun earlier -> earlier.active <> state.active))
                    || not (readers.ContainsKey key)
                    || (old
                        |> Option.forall (fun prior ->
                            not (obj.ReferenceEquals(prior.messages, view.messages))
                            || not (obj.ReferenceEquals(prior.streams, view.streams))))

                if changed then
                    readers.Add(key, projectGroupReader old view (state.interaction.reader key))
                else
                    readers
            | None -> readers

        let readers =
            match ClientState.rewindTarget state with
            | Some id when
                targets.Contains state.selected
                || (previous
                    |> Option.forall (fun old ->
                        ClientState.rewindTarget old <> Some id
                        || (old.panel |> Option.map _.scope) <> (state.panel |> Option.map _.scope)))
                ->
                let key = state.readerKey
                let reader = readers.TryFind key |> Option.defaultWith (fun () -> TranscriptState())
                readers.Add(key, reader.ScrollToEntry id)
            | _ -> readers

        { state with
            conversations = conversations
            presentationUpdates = Set.empty
            interaction =
                { state.interaction with
                    readers = readers
                }
        }

    /// Actual arranged canvas bounds are a preparation input, never reading state.
    let internal prepareReaderLayouts
        layoutConversation
        targets
        (bounds: string -> Rect option)
        (state: ClientSnapshot)
        =
        let conversationKey = state.readerKey

        let readers =
            (state.interaction.readers, targets)
            ||> Seq.fold (fun readers key ->
                match readers.TryFind key with
                | None -> readers
                | Some reader ->
                    let canvas =
                        if key = conversationKey then
                            Some "conversation"
                        else
                            match key with
                            | ReaderKey.Panel(scope, _, _, slot) ->
                                state.panel
                                |> Option.filter (fun active -> active.scope = scope)
                                |> Option.bind (fun active ->
                                    slot |> Option.map (PanelWidgets.readerKey >> active.keyScope.key))
                            | _ -> None

                    match canvas |> Option.bind bounds with
                    | Some viewport ->
                        let prepared =
                            if key = conversationKey then
                                layoutConversation viewport reader
                            else
                                reader.Layout(viewport.Width, viewport.Height)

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
                        readers = readers
                    }
            }
