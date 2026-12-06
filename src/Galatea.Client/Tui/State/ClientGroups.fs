namespace Galatea.Tui

open System
open System.Runtime.CompilerServices
open Galatea.App.Common
open System.Text
open Galatea.Protocol
open Galatea.Terminal

module internal ClientGroups =
    open ClientRequests
    open ClientState

    let private empty snapshot =
        {
            order = GroupOrder.Parallel
            note = false
            snapshot = snapshot
            answerOptions = Map.empty
            messages = Map.empty
            streams = Map.empty
            syncedThrough = 0L
            historyRequest = None
        }

    let private change cid transform (state: ClientSnapshot) =
        { state with
            groupDirectory =
                state.groupDirectory
                |> Map.change cid (Option.map (fun entry -> entry.mapView transform))
        }

    let selectAnswer cid sid question row =
        change cid (fun view ->
            { view with
                answerOptions = view.answerOptions.Add((sid, question), row)
            })

    let private deleted id (state: ClientSnapshot) =
        match state.groupDirectory.TryFind id with
        | Some GroupDirectoryEntry.Deleted -> true
        | _ -> false

    let private updateDirectory id entry (state: ClientSnapshot) =
        match entry with
        | GroupDirectoryEntry.Listed _ when
            deleted id state
            || (state.groupRead |> Option.exists (fun read -> read.changed.Contains id))
            ->
            state
        | GroupDirectoryEntry.Viewed _ when deleted id state -> state
        | _ ->
            let read =
                match entry with
                | GroupDirectoryEntry.Viewed _ ->
                    state.groupRead
                    |> Option.map (fun read ->
                        { read with
                            changed = read.changed.Add id
                        })
                | _ -> state.groupRead

            { state with
                groupDirectory = state.groupDirectory.Add(id, entry)
                groupRead = read
            }

    let private canStream (member_: GroupMember) =
        not member_.muted
        && member_.turn_active = Some true
        && match member_.state with
           | Some(SessionRunState.Running | SessionRunState.Waiting) -> true
           | _ -> false

    let private settleQuestions cid settled (state: ClientSnapshot) =
        let keep group sid question =
            group <> cid || not (settled (sid, question))

        let state =
            change
                cid
                (fun view ->
                    { view with
                        answerOptions = view.answerOptions |> Map.filter (fun key _ -> not (settled key))
                    })
                state

        { state with
            pending =
                state.pending
                |> Map.filter (fun _ pending ->
                    match pending.context, pending.request with
                    | RequestContext.GroupAnswer group, Request.AnswerPayload(sid, question, _) ->
                        keep group sid question
                    | _ -> true)
            interaction =
                { state.interaction with
                    editors =
                        state.interaction.editors
                        |> Map.filter (fun key _ ->
                            match key with
                            | EditorKey.GroupAnswer(group, sid, question) -> keep group sid question
                            | _ -> true)
                }
        }

    let private clearAnswerErrors cid (retained: Set<string * string>) (state: ClientSnapshot) =
        let feedback =
            state.feedback.conditions
            |> Map.fold
                (fun feedback owner _ ->
                    match owner with
                    | FeedbackOwner.Request(target,
                                            ClientOperation.GroupAnswer,
                                            RequestSource.Answer(session, question)) when
                        target = cid && not (retained.Contains(session, question))
                        ->
                        ClientFeedback.resolve owner feedback
                    | _ -> feedback)
                state.feedback

        { state with feedback = feedback }

    let private mergeSnapshot (snapshot: GroupSnapshot) (state: ClientSnapshot) =
        let members =
            snapshot.members
            |> List.map (fun m ->
                if m.turn_active = Some true then
                    m
                else
                    { m with question = None })

        let snapshot = { snapshot with members = members }
        let cid = snapshot.group_id

        let previous = state.groupView cid

        let streamingMembers =
            snapshot.members |> List.filter canStream |> List.map _.session_id |> Set.ofList

        let questions members =
            members
            |> List.choose (fun (member_: GroupMember) ->
                member_.question |> Option.map (fun q -> member_.session_id, q.id))
            |> Set.ofList

        let retained = questions snapshot.members

        let settled =
            previous
            |> Option.map (fun view -> Set.difference (questions view.snapshot.members) retained)
            |> Option.defaultValue Set.empty

        let state =
            if settled.IsEmpty then
                state
            else
                settleQuestions cid settled.Contains state

        let state = clearAnswerErrors cid retained state
        let view = state.groupView cid |> Option.defaultWith (fun () -> empty snapshot)

        let view =
            { view with
                snapshot =
                    { snapshot with
                        latest_seq = max view.snapshot.latest_seq snapshot.latest_seq
                    }
                streams =
                    view.streams
                    |> Map.filter (fun sessionId _ -> streamingMembers.Contains sessionId)
            }

        updateDirectory cid (GroupDirectoryEntry.Viewed view) state

    let private send cid scope operation state =
        let id, next = requestId state
        sendAs cid scope RequestContext.Default (Request.Group(id, operation)) next

    let manage operation (state: ClientSnapshot) =
        send state.selected (state.panel |> Option.map _.scope) operation state

    let private isGroupList (pending: PendingRequest) =
        match pending.request with
        | Request.Group(_, GroupRequest.List _) -> true
        | _ -> false

    let groupListPending (state: ClientSnapshot) =
        state.pending |> Map.exists (fun _ -> isGroupList)

    let private listFor query (state: ClientSnapshot) =
        let changed = query <> state.groupListQuery

        if state.connected && (changed || not (groupListPending state)) then
            let state =
                if changed then
                    let directory =
                        state.groupDirectory
                        |> Map.toSeq
                        |> Seq.choose (fun (id, entry) ->
                            match entry with
                            | GroupDirectoryEntry.Listed(_, view) ->
                                view |> Option.map (fun detail -> id, GroupDirectoryEntry.Unlisted detail)
                            | _ -> Some(id, entry))
                        |> Map.ofSeq

                    { state with
                        groupDirectory = directory
                        pending = state.pending |> Map.filter (fun _ -> isGroupList >> not)
                    }
                else
                    state

            let id, next = requestId state

            sendBackground
                state.selected
                None
                RequestContext.Default
                (Request.Group(id, GroupRequest.List(query, None)))
                { next with
                    groupListQuery = query
                    groupListError = None
                    groupRead = Some GroupListRead.Empty
                }
        else
            state, []

    let list (state: ClientSnapshot) =
        let browsers = Option.toList state.panel @ List.map fst state.coveredPanels

        match
            browsers
            |> List.tryPick (fun panel -> panel.sessions |> Option.filter (fun b -> not b.attentionOnly))
        with
        | Some browser -> listFor (HubModel.query browser).query state
        | None -> state, []

    let refilter query (state: ClientSnapshot) =
        if query = state.groupListQuery then
            state, []
        else
            listFor query state

    let matchingGroups (query: string option) (state: ClientSnapshot) =
        let matches (text: string) =
            query
            |> Option.forall (fun value -> text.Contains(value, StringComparison.OrdinalIgnoreCase))

        let matchesTitleOrId (row: GroupSummary) =
            matches row.title || matches row.group_id

        state.groupDirectory.Values
        |> Seq.choose (fun entry ->
            match entry with
            | GroupDirectoryEntry.Listed(row, _) when query = state.groupListQuery || matchesTitleOrId row -> Some row
            | GroupDirectoryEntry.Viewed view when
                matches view.snapshot.title
                || matches view.snapshot.group_id
                || List.exists (fun (member_: GroupMember) -> matches member_.handle) view.snapshot.members
                ->
                Some(GroupSummary.ofSnapshot view.snapshot)
            | _ -> None)
        |> Seq.sortBy (fun row -> -row.updated_at, row.group_id)
        |> List.ofSeq

    let historyFailure cid (state: ClientSnapshot) =
        state.feedback.conditions.TryFind(operationOwner cid ClientOperation.GroupHistory)

    let catchUp cid (state: ClientSnapshot) =
        match state.groupView cid with
        | Some view when
            state.connected
            && desiredGroupSubscription state = Some cid
            && view.historyRequest.IsNone
            && view.syncedThrough < view.snapshot.latest_seq
            ->
            let id, next = requestId state

            let next =
                change
                    cid
                    (fun view -> { view with historyRequest = Some id })
                    { next with
                        feedback =
                            ClientFeedback.resolve (operationOwner cid ClientOperation.GroupHistory) next.feedback
                    }

            sendBackground
                cid
                None
                RequestContext.Default
                (Request.Group(id, GroupRequest.History(cid, Some view.syncedThrough)))
                next
        | _ -> state, []

    let private show cid state =
        { state with
            active = ActiveSurface.Group cid
            interaction =
                { state.interaction with
                    focusIntent = FocusIntent.Composer
                }
            groupOpenVersion = state.groupOpenVersion + 1L
            groupReturn = None
            feedback =
                { state.feedback with
                    progress = None
                    actionOwner = None
                }
        }
        |> PanelRouter.showConversation

    let private subscriptionOwner cid =
        operationOwner cid ClientOperation.GroupSubscription

    let private editorPanel snapshot =
        GroupEditorModel.Empty(GroupEditorMode.Manage(GroupManagement.Create snapshot))
        |> GroupEditorModel.seed (GroupForms.groupSeed snapshot)
        |> GroupDetail.Edit
        |> PanelPage.GroupEditor

    let manageGroup (view: GroupView) state =
        state |> PanelRouter.openPanel (editorPanel view.snapshot), []

    let openGroup cid (state: ClientSnapshot) =
        if (state.groupView cid).IsSome then
            show cid state |> catchUp cid
        elif state.connected && not (deleted cid state) then
            { state with
                groupOpenVersion = state.groupOpenVersion + 1L
            }
            |> PanelRouter.openPanel (PanelPage.GroupEditor(GroupDetail.Loading cid)),
            []
        else
            state, []

    let openSession sid (state: ClientSnapshot) =
        match state.activeGroup with
        | Some view when view.snapshot.members |> List.exists (fun m -> m.session_id = sid) ->
            let cid = view.snapshot.group_id

            let returning =
                {
                    groupId = cid
                    session = sid
                    bookmark = (state.interaction.reader (ReaderKey.Group cid)).Bookmark()
                }

            let next, effects = selectSession false sid state

            { next with
                groupReturn = Some returning
            },
            effects
        | _ -> state, []

    let returnToGroup (state: ClientSnapshot) =
        match state.groupReturn with
        | Some returning when (state.groupView returning.groupId).IsSome ->
            let key = ReaderKey.Group returning.groupId
            let reader = (state.interaction.reader key).RestoreBookmark returning.bookmark

            openGroup
                returning.groupId
                { state with
                    interaction =
                        { state.interaction with
                            readers = state.interaction.readers.Add(key, reader)
                        }
                }
        | _ -> state, []

    let leaveSubscription group state =
        let next = { state with subscribedGroup = None }

        match group with
        | Some cid -> change cid (fun view -> { view with streams = Map.empty }) next
        | None -> next

    let private mergeMessage (message: GroupMessage) (view: GroupView) =
        { view with
            messages = view.messages.Add(message.seq, message)
            snapshot =
                { view.snapshot with
                    latest_seq = max view.snapshot.latest_seq message.seq
                }
        }

    let private receiveMessage cid (message: GroupMessage) state =
        if desiredGroupSubscription state = Some cid then
            change
                cid
                (fun view ->
                    let caughtUp =
                        state.subscribedGroup = Some cid
                        && view.historyRequest.IsNone
                        && view.syncedThrough >= view.snapshot.latest_seq

                    { mergeMessage message view with
                        streams =
                            message.sender.sessionId
                            |> Option.map view.streams.Remove
                            |> Option.defaultValue view.streams
                        syncedThrough =
                            if caughtUp then
                                max view.syncedThrough message.seq
                            else
                                view.syncedThrough
                    })
                state
        else
            state

    let private receiveHistory id (page: GroupHistory) (state: ClientSnapshot) =
        match state.groupView page.group_id with
        | Some view when view.historyRequest = Some id ->
            let cursor =
                page.next_after
                |> Option.orElseWith (fun () -> page.messages |> List.tryLast |> Option.map _.seq)
                |> Option.defaultValue view.syncedThrough

            let next =
                change
                    page.group_id
                    (fun view ->
                        { List.fold (fun current message -> mergeMessage message current) view page.messages with
                            historyRequest = None
                            syncedThrough = max view.syncedThrough cursor
                        })
                    state

            if cursor > view.syncedThrough then
                catchUp page.group_id next
            else
                next, []
        | _ -> state, []

    let private receiveDelta cid sessionId handle (text: string) state =
        let append (view: GroupView) =
            if
                view.snapshot.members
                |> List.exists (fun m -> m.session_id = sessionId && canStream m)
            then
                let previous =
                    view.streams.TryFind sessionId
                    |> Option.defaultWith (fun () ->
                        {
                            handle = handle
                            text = ClientText.ofString ""
                            utf8Bytes = 0L
                        })

                let remaining = GroupLimits.maximumContentBytes - previous.utf8Bytes

                let suffix = UnicodeText.prefixUtf8Bytes remaining text

                if suffix = "" then
                    view
                else
                    { view with
                        streams =
                            view.streams.Add(
                                sessionId,
                                {
                                    handle = handle
                                    text = ClientText.append suffix previous.text
                                    utf8Bytes = previous.utf8Bytes + int64 (Encoding.UTF8.GetByteCount suffix)
                                }
                            )
                    }
            else
                view

        if desiredGroupSubscription state = Some cid then
            change cid append state
        else
            state

    let private messageEntry (message: GroupMessage) =
        {
            id = message.id
            kind =
                match message.sender with
                | GroupSender.User -> TranscriptKind.UserMessage
                | GroupSender.Agent _ -> TranscriptKind.AssistantMessage
                | GroupSender.System -> TranscriptKind.Notice
            summary = TranscriptSummary.plain ("@" + message.sender.handle)
            text = message.content
            readFailed = false
            state = ItemState.Complete
            complete = true
            expanded = true
        }

    let private history =
        ConditionalWeakTable<Map<int64, GroupMessage>, TranscriptEntry list * Lazy<Map<string, TranscriptEntry>>>()

    let private historyEntries messages =
        history.GetValue(
            messages,
            fun source ->
                let entries = Map.values source |> Seq.map messageEntry |> List.ofSeq
                entries, lazy (entries |> List.map (fun entry -> entry.id, entry) |> Map.ofList)
        )

    let private streamPrefix = "group-stream:"

    let private streamEntry id (stream: GroupStream) text =
        {
            id = id
            kind = TranscriptKind.AssistantMessage
            summary = TranscriptSummary.plain ("@" + stream.handle)
            text = text
            readFailed = false
            state = ItemState.Streaming
            complete = false
            expanded = true
        }

    let tryStream (view: GroupView) (entryId: string) =
        if entryId.StartsWith(streamPrefix, StringComparison.Ordinal) then
            view.streams.TryFind(entryId.Substring streamPrefix.Length)
        else
            None

    let tryEntry (view: GroupView) includeBody entryId =
        match tryStream view entryId with
        | Some stream ->
            let text =
                if includeBody then
                    ClientText.materialize stream.text
                else
                    ""

            Some(streamEntry entryId stream text)
        | None ->
            let _, byId = historyEntries view.messages
            byId.Value.TryFind entryId

    let entries (view: GroupView) =
        let entries, _ = historyEntries view.messages

        if view.streams.IsEmpty then
            entries
        else
            [
                yield! entries
                for KeyValue(sid, stream) in
                    view.streams |> Seq.sortBy (fun (KeyValue(sid, stream)) -> stream.handle, sid) do
                    yield streamEntry (streamPrefix + sid) stream (ClientText.materialize stream.text)
            ]

    let eligible (member_: GroupMember) =
        not member_.muted
        && member_.state.IsSome
        && member_.state <> Some SessionRunState.Closed

    let canContinue (state: ClientSnapshot) (view: GroupView) =
        state.connected
        && not view.snapshot.archived
        && List.exists eligible view.snapshot.members

    let continueGroup (state: ClientSnapshot) =
        match state.activeGroup with
        | Some view when canContinue state view ->
            let group = view.snapshot.group_id
            send group None (GroupRequest.Continue group) state
        | _ -> state, []

    let sendingPost cid (state: ClientSnapshot) =
        state.pending
        |> Map.exists (fun _ p -> p.target = cid && p.operation = ClientOperation.GroupPost && not p.unconfirmed)

    let postReason (state: ClientSnapshot) (view: GroupView) =
        if view.snapshot.archived then
            Some "This group is archived."
        elif not state.connected then
            Some "Reconnect to send."
        elif
            state.pending
            |> Map.exists (fun _ pending ->
                match pending.request with
                | Request.Group(_, GroupRequest.Post(cid, _, _)) -> cid = view.snapshot.group_id
                | _ -> false)
        then
            Some "A group message is awaiting confirmation."
        else
            None

    let private mention =
        System.Text.RegularExpressions.Regex(
            @"(?<![\p{L}\p{N}_@/.-])@([a-zA-Z0-9][a-zA-Z0-9_-]{0,63})(?![\p{L}\p{N}_/-]|\.[a-zA-Z0-9])",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant
        )

    let private targetFor coordinator (view: GroupView) note text =
        let members = view.snapshot.members

        let names =
            mention.Matches(text: string)
            |> Seq.map (fun hit -> hit.Groups[1].Value.ToLowerInvariant())
            |> Seq.distinct
            |> Seq.toList

        let all () = Ok(GroupDispatch.All view.order)

        if note || view.note then
            Ok GroupDispatch.NoteOnly
        elif List.contains "all" names then
            all ()
        elif not names.IsEmpty then
            names
            |> ResultWorkflow.traverse (fun name ->
                match
                    members
                    |> List.tryFind (fun m -> m.handle.Equals(name, StringComparison.OrdinalIgnoreCase))
                with
                | Some m when eligible m -> Ok m.handle
                | _ -> Error("Unavailable member @" + name))
            |> Result.map (fun handles -> GroupDispatch.Handles(handles, view.order))
        else
            match coordinator with
            | Some m when eligible m -> Ok GroupDispatch.Coordinator
            | Some m -> Error("Coordinator @" + m.handle + " is unavailable.")
            | None -> all ()

    let target (view: GroupView) note text =
        targetFor (view.snapshot.members |> List.tryFind _.is_coordinator) view note text

    let targetLabel (view: GroupView) text =
        let coordinator = view.snapshot.members |> List.tryFind _.is_coordinator

        match targetFor coordinator view false text with
        | Error reason -> reason
        | Ok GroupDispatch.NoteOnly -> "→ note"
        | Ok GroupDispatch.Coordinator ->
            coordinator
            |> Option.map (fun member_ -> "→ @" + member_.handle)
            |> Option.defaultValue ""
        | Ok(GroupDispatch.All order) ->
            $"→ @all ({(view.snapshot.members |> List.filter eligible |> List.length)}) · {order.key}"
        | Ok(GroupDispatch.Handles(names, order)) -> "→ @" + String.concat ", @" names + " · " + order.key

    let toggleOrder (state: ClientSnapshot) =
        match state.activeGroup with
        | Some view ->
            change
                view.snapshot.group_id
                (fun v ->
                    { v with
                        order =
                            if v.order = GroupOrder.Parallel then
                                GroupOrder.Serial
                            else
                                GroupOrder.Parallel
                    })
                state,
            []
        | None -> state, []

    let toggleNote (state: ClientSnapshot) =
        match state.activeGroup with
        | Some view -> change view.snapshot.group_id (fun v -> { v with note = not v.note }) state, []
        | None -> state, []

    let post note (state: ClientSnapshot) =
        match state.activeGroup with
        | None -> state, []
        | Some view ->
            let editor = composerEditor state
            let text = editor.Text

            let reason =
                postReason state view
                |> Option.orElseWith (fun () ->
                    if int64 (Encoding.UTF8.GetByteCount text) > GroupLimits.maximumContentBytes then
                        Some "Group messages must be at most 16 KiB of UTF-8."
                    else
                        None)

            match reason, target view note text with
            | Some reason, _
            | _, Error reason -> validationFailed ClientOperation.GroupPost reason state
            | None, _ when String.IsNullOrWhiteSpace text -> state, []
            | None, Ok intent ->
                let cid = view.snapshot.group_id
                let id, next = requestId state

                let next, effects =
                    sendAs
                        cid
                        None
                        RequestContext.Default
                        (Request.Group(id, GroupRequest.Post(cid, text, intent)))
                        next

                let cleared = editor.Replace ""

                next
                |> ClientEditors.set (EditorKey.GroupMessage cid) cleared
                |> ClientDrafts.track
                    id
                    (ActiveSurface.Group cid)
                    (SubmittedPrompt.Editor(editor, Some cleared.Version, [])),
                effects

    let fail id request reason (state: ClientSnapshot) =
        match request with
        | GroupRequest.History(cid, _) ->
            change
                cid
                (fun view ->
                    if view.historyRequest = Some id then
                        { view with historyRequest = None }
                    else
                        view)
                state
        | GroupRequest.Post _ -> ClientDrafts.recover id AdmissionState.Refused state
        | GroupRequest.List _ ->
            { state with
                groupListError = Some reason
                groupRead = None
            }
        | _ -> state

    let disconnected (state: ClientSnapshot) =
        { state with
            subscribedGroup = None
            groupRead = None
            groupDirectory =
                state.groupDirectory
                |> Map.filter (fun _ entry ->
                    match entry with
                    | GroupDirectoryEntry.Deleted -> false
                    | _ -> true)
                |> Map.map (fun _ entry ->
                    entry.mapView (fun view ->
                        { view with
                            historyRequest = None
                            streams = Map.empty
                        }))
        }

    let private delete cid (state: ClientSnapshot) =
        let state =
            settleQuestions cid (fun _ -> true) state |> clearAnswerErrors cid Set.empty

        let key = EditorKey.GroupMessage cid
        let editor = state.interaction.editor key

        let state =
            if String.IsNullOrWhiteSpace editor.Text then
                state
            else
                let id, next = requestId state
                let reason = "The group was deleted. Draft preserved in Alerts."

                ClientDrafts.retain
                    id
                    (ActiveSurface.Group cid)
                    editor
                    []
                    AdmissionState.NotSent
                    { next with
                        feedback =
                            ClientFeedback.report (localOwner cid ClientOperation.Recovery) id None reason next.feedback
                    }

        let next =
            { updateDirectory cid GroupDirectoryEntry.Deleted state with
                subscribedGroup = state.subscribedGroup |> Option.filter ((<>) cid)
                groupReturn = state.groupReturn |> Option.filter (fun returning -> returning.groupId <> cid)
                interaction =
                    { state.interaction with
                        editors = state.interaction.editors.Remove key
                        readers = state.interaction.readers.Remove(ReaderKey.Group cid)
                    }
            }

        let next =
            (next, state.pending)
            ||> Map.fold (fun current id pending ->
                match pending.request with
                | Request.Group(_, GroupRequest.Post(group, _, _)) when group = cid ->
                    ClientDrafts.recover
                        id
                        AdmissionState.Unknown
                        { current with
                            pending = current.pending.Remove id
                            feedback = ClientFeedback.resolve (requestOwner pending) current.feedback
                        }
                | _ -> current)

        if state.active = ActiveSurface.Group cid then
            let next =
                { next with
                    active = ActiveSurface.Session state.lastSession
                }

            match next.panel with
            | Some {
                       state = PanelPage.Hub _ | PanelPage.GroupEditor _
                   } ->
                { next with
                    panelStack =
                        PanelStack.create
                            next.panel
                            (next.coveredPanels
                             |> List.filter (fun (panel, _) -> panel.name <> PanelKind.Question))
                }
                |> PanelRouter.evictClosed
            | _ -> PanelRouter.showConversation next
        else
            next

    let private closeDeletedDetail cid (state: ClientSnapshot) =
        let deleted (panel: ClientPanel) =
            match panel.state with
            | PanelPage.GroupEditor(GroupDetail.ConfirmDelete(group, _) | GroupDetail.Loading group)
            | PanelPage.GroupEditor(GroupDetail.Edit {
                                                         mode = GroupEditorMode.Manage {
                                                                                           snapshot = {
                                                                                                          group_id = group
                                                                                                      }
                                                                                       }
                                                     }) -> group = cid
            | _ -> false

        let next =
            { state with
                panelStack = PanelStack.create state.panel (state.coveredPanels |> List.filter (fst >> deleted >> not))
            }

        if next.panel |> Option.exists deleted then
            PanelRouter.pop next
        else
            PanelRouter.evictClosed next

    let subscriptionFailed cid (problem: ProtocolProblem) (state: ClientSnapshot) =
        if desiredGroupSubscription state <> Some cid then
            state, []
        else
            let refused = problem.code = ProblemCode.Refused

            let next =
                if refused then
                    delete cid state |> closeDeletedDetail cid
                else
                    state

            let next =
                match next.panel with
                | Some {
                           state = PanelPage.GroupEditor(GroupDetail.Loading group)
                       } when group = cid ->
                    PanelRouter.update
                        (fun panel ->
                            { panel with
                                notice = Some(PanelNotice.Attention problem.text)
                            })
                        next
                | _ -> next

            let owner = subscriptionOwner cid

            let target =
                if next.active = ActiveSurface.Group cid then
                    Some cid
                else
                    None

            let feedback =
                ClientFeedback.report owner (defaultArg problem.id cid) target problem.text next.feedback

            { next with
                feedback =
                    { feedback with
                        actionOwner = Some owner
                    }
            },
            []

    let private listPage (summaries: GroupSummary list) continued (state: ClientSnapshot) =
        let read = state.groupRead |> Option.defaultValue GroupListRead.Empty

        let next =
            (state, summaries)
            ||> List.fold (fun current row ->
                updateDirectory row.group_id (GroupDirectoryEntry.Listed(row, current.groupView row.group_id)) current)

        let members =
            (read.members, summaries) ||> List.fold (fun ids row -> ids.Add row.group_id)

        if continued then
            { next with
                groupRead = Some { read with members = members }
            }
        else
            let directory =
                next.groupDirectory
                |> Map.toSeq
                |> Seq.choose (fun (id, entry) ->
                    if members.Contains id || read.changed.Contains id || deleted id next then
                        Some(id, entry)
                    else
                        entry.view |> Option.map (fun view -> id, GroupDirectoryEntry.Unlisted view))
                |> Map.ofSeq

            { next with
                groupDirectory = directory
                groupRead = None
            }

    let private reply id response (state: ClientSnapshot) =
        match state.pending.TryFind id with
        | Some pending ->
            let next =
                { state with
                    pending = state.pending.Remove id
                }

            let ownsPage = state.panel |> Option.exists (PanelRouter.matchesRequest pending id)
            let completed = PanelRouter.complete pending id next

            match pending.request, response with
            | Request.Group(_, GroupRequest.List(query, _)), GroupReply.Listed(summaries, nextCursor) ->
                let next = listPage summaries nextCursor.IsSome next

                match nextCursor with
                | None -> next, []
                | Some cursor ->
                    let id, next = requestId next

                    sendBackground
                        next.selected
                        None
                        RequestContext.Default
                        (Request.Group(id, GroupRequest.List(query, Some cursor)))
                        next
            | _, GroupReply.History page -> receiveHistory id page completed
            | _, GroupReply.Posted message ->
                change
                    message.group_id
                    (mergeMessage message)
                    { completed with
                        drafts = completed.drafts.Remove id
                        feedback = ClientFeedback.resolve (requestOwner pending) completed.feedback
                    },
                []
            | _, GroupReply.Deleted cid -> delete cid completed |> closeDeletedDetail cid, []
            | Request.Group(_, GroupRequest.Edit _), GroupReply.Saved cid when not (deleted cid next) ->
                next
                |> PanelRouter.reply pending id (fun panel ->
                    { panel with
                        request = None
                        notice = None
                        state =
                            match next.groupView cid with
                            | Some group -> editorPanel group.snapshot
                            | None -> panel.state
                    })
                |> catchUp cid
            | Request.Group(_, (GroupRequest.Create _ | GroupRequest.CreateFromPreset _)), GroupReply.Saved cid when
                not (deleted cid next)
                ->
                if ownsPage then
                    completed
                    |> PanelRouter.update (fun panel ->
                        { panel with
                            state = PanelPage.GroupEditor(GroupDetail.Loading cid)
                            notice = None
                        }),
                    []
                else
                    { completed with
                        pending =
                            completed.pending
                            |> Map.filter (fun _ pending ->
                                match pending.request with
                                | Request.Group(_, GroupRequest.List _) -> false
                                | _ -> true)
                    }
                    |> list
            | _ -> completed, []
        | None -> state, []

    let receive notification (state: ClientSnapshot) =
        match notification with
        | ServerFrame.Reply(HostReply.Group(id, GroupReply.Subscribed(Some snapshot))) when
            desiredGroupSubscription state = Some snapshot.group_id
            && not (deleted snapshot.group_id state)
            ->
            let cid = snapshot.group_id

            let next =
                mergeSnapshot
                    snapshot
                    { state with
                        subscribedGroup = Some cid
                        pending = state.pending.Remove id
                    }

            match next.panel with
            | Some {
                       state = PanelPage.GroupEditor(GroupDetail.Loading group)
                   } when group = cid -> show cid next |> catchUp cid
            | _ -> catchUp cid next
        | ServerFrame.Reply(HostReply.Group(id, GroupReply.Subscribed None)) when
            (desiredGroupSubscription state).IsNone
            ->
            { state with
                subscribedGroup = None
                pending = state.pending.Remove id
            },
            []
        | ServerFrame.Reply(HostReply.Group(id, response)) -> reply id response state
        | ServerFrame.Event(HostEvent.GroupUpdated snapshot) when (state.groupView snapshot.group_id).IsSome ->
            mergeSnapshot snapshot state, []
        | ServerFrame.Event(HostEvent.GroupDeleted cid) -> delete cid state |> closeDeletedDetail cid, []
        | ServerFrame.Event(HostEvent.GroupMessage(cid, _, _, message)) -> receiveMessage cid message state, []
        | ServerFrame.Event(HostEvent.GroupDelta(cid, sid, handle, text)) -> receiveDelta cid sid handle text state, []
        | _ -> state, []

    let settleAnswer cid sid question (state: ClientSnapshot) =
        change
            cid
            (fun view ->
                { view with
                    snapshot =
                        { view.snapshot with
                            members =
                                view.snapshot.members
                                |> List.map (fun m ->
                                    if
                                        m.session_id = sid && (m.question |> Option.exists (fun q -> q.id = question))
                                    then
                                        { m with question = None }
                                    else
                                        m)
                        }
                })
            (settleQuestions cid ((=) (sid, question)) state)
