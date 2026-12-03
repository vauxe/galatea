namespace Galatea.Tui

open System
open System.Runtime.CompilerServices
open Galatea.App.Common
open System.Text
open Galatea.Protocol
open Galatea.Terminal

module internal ClientChannels =
    open ClientRequests
    open ClientState

    let private empty snapshot =
        { order = GroupOrder.Parallel
          note = false
          snapshot = snapshot
          messages = Map.empty
          streams = Map.empty
          syncedThrough = 0L
          historyRequest = None }

    let private change cid transform (state: ClientSnapshot) =
        { state with
            channels = state.channels |> Map.change cid (Option.map transform) }

    let private canStream (member_: GroupMember) =
        not member_.muted
        && member_.turn_active = Some true
        && match member_.state with
           | Some(SessionRunState.Running | SessionRunState.Waiting) -> true
           | _ -> false

    let private settleQuestions cid settled (state: ClientSnapshot) =
        let keep group sid question =
            group <> cid || not (settled (sid, question))

        { state with
            groupAnswerOptions =
                state.groupAnswerOptions
                |> Map.filter (fun (group, sid, question) _ -> keep group sid question)
            pending =
                state.pending
                |> Map.filter (fun _ pending ->
                    match pending.context, pending.request with
                    | RequestContext.ChannelAnswer group, Request.AnswerPayload(sid, question, _) ->
                        keep group sid question
                    | _ -> true)
            interaction =
                { state.interaction with
                    editors =
                        state.interaction.editors
                        |> Map.filter (fun key _ ->
                            match key with
                            | EditorKey.GroupAnswer(group, sid, question) -> keep group sid question
                            | _ -> true) } }

    let private clearAnswerErrors cid (retained: Set<string * string>) (state: ClientSnapshot) =
        let feedback =
            state.feedback.conditions
            |> Map.fold
                (fun feedback owner _ ->
                    match owner with
                    | FeedbackOwner.Request(target,
                                            ClientOperation.ChannelAnswer,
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

        let view =
            state.channels.TryFind cid |> Option.defaultWith (fun () -> empty snapshot)

        let streamingMembers =
            snapshot.members |> List.filter canStream |> List.map _.session_id |> Set.ofList

        let questions members =
            members
            |> List.choose (fun (member_: GroupMember) ->
                member_.question |> Option.map (fun q -> member_.session_id, q.id))
            |> Set.ofList

        let retained = questions snapshot.members
        let settled = Set.difference (questions view.snapshot.members) retained

        let state =
            if settled.IsEmpty then
                state
            else
                settleQuestions cid settled.Contains state

        let state = clearAnswerErrors cid retained state
        let summary = GroupSummary.ofSnapshot snapshot

        { state with
            groupSummaries =
                state.groupSummaries
                |> List.map (fun group -> if group.group_id = cid then summary else group)
            channels =
                state.channels.Add(
                    cid,
                    { view with
                        snapshot =
                            { snapshot with
                                latest_seq = max view.snapshot.latest_seq snapshot.latest_seq }
                        streams =
                            view.streams
                            |> Map.filter (fun sessionId _ -> streamingMembers.Contains sessionId) }
                ) }

    let private applySnapshot (snapshot: GroupSnapshot) (state: ClientSnapshot) =
        if state.deletedGroups.Contains snapshot.group_id then
            state
        else
            mergeSnapshot snapshot state

    let private send cid scope operation state =
        let id, next = requestId state
        sendAs cid scope RequestContext.Default (Request.Group(id, operation)) next

    let manage operation (state: ClientSnapshot) =
        send state.selected (state.panel |> Option.map _.scope) operation state

    let groupListPending (state: ClientSnapshot) =
        state.pending
        |> Map.exists (fun _ pending ->
            match pending.request with
            | Request.Group(_, GroupRequest.List _) -> true
            | _ -> false)

    let list (state: ClientSnapshot) =
        let needsGroups (panel: ClientPanel) =
            panel.sessions |> Option.exists (fun browser -> not browser.attentionOnly)

        if
            state.connected
            && PanelRouter.exists needsGroups state
            && not (groupListPending state)
        then
            let id, next = requestId state
            let next = { next with groupListError = None }
            sendBackground state.selected None RequestContext.Default (Request.Group(id, GroupRequest.List None)) next
        else
            state, []

    let matchingGroups (query: string) (groups: GroupSummary list) =
        let matches (text: string) =
            text.Contains(query, StringComparison.OrdinalIgnoreCase)

        groups
        |> List.filter (fun group ->
            matches group.title
            || matches group.group_id
            || List.exists matches group.handles)
        |> List.sortBy (fun group -> -group.updated_at, group.group_id)

    let historyFailure cid (state: ClientSnapshot) =
        state.feedback.conditions.TryFind(operationOwner cid ClientOperation.ChannelHistory)

    let catchUp cid (state: ClientSnapshot) =
        match state.channels.TryFind cid with
        | Some view when
            state.connected
            && desiredChannelSubscription state = Some cid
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
                            ClientFeedback.resolve (operationOwner cid ClientOperation.ChannelHistory) next.feedback }

            sendBackground
                cid
                None
                RequestContext.Default
                (Request.Group(id, GroupRequest.History(cid, Some view.syncedThrough)))
                next
        | _ -> state, []

    let private show cid state =
        { state with
            active = ActiveSurface.Channel cid
            interaction =
                { state.interaction with
                    focusIntent = FocusIntent.Composer }
            channelOpenVersion = state.channelOpenVersion + 1L
            channelReturn = None
            feedback =
                { state.feedback with
                    progress = None
                    actionOwner = None } }
        |> PanelRouter.showConversation

    let private subscriptionOwner cid =
        operationOwner cid ClientOperation.ChannelSubscription

    let private editorPanel snapshot =
        GroupEditorModel.Empty(GroupEditorMode.Manage snapshot)
        |> GroupEditorModel.seed (GroupForms.channelSeed snapshot)
        |> ChannelDetail.Edit
        |> PanelPage.GroupEditor

    let manageGroup (view: ChannelView) state =
        state |> PanelRouter.openPanel (editorPanel view.snapshot), []

    let openChannel cid (state: ClientSnapshot) =
        if state.channels.ContainsKey cid then
            show cid state |> catchUp cid
        elif state.connected && not (state.deletedGroups.Contains cid) then
            { state with
                channelOpenVersion = state.channelOpenVersion + 1L }
            |> PanelRouter.openPanel (PanelPage.GroupEditor(ChannelDetail.Loading cid)),
            []
        else
            state, []

    let openSession sid (state: ClientSnapshot) =
        match state.activeChannel with
        | Some view when view.snapshot.members |> List.exists (fun m -> m.session_id = sid) ->
            let cid = view.snapshot.group_id

            let returning =
                { channelId = cid
                  bookmark = (state.interaction.reader (ReaderKey.Channel cid)).Bookmark() }

            let next, effects = selectSession false sid state

            { next with
                channelReturn = Some returning },
            effects
        | _ -> state, []

    let returnToChannel (state: ClientSnapshot) =
        match state.channelReturn with
        | Some returning when state.channels.ContainsKey returning.channelId ->
            let key = ReaderKey.Channel returning.channelId
            let reader = (state.interaction.reader key).RestoreBookmark returning.bookmark

            openChannel
                returning.channelId
                { state with
                    interaction =
                        { state.interaction with
                            readers = state.interaction.readers.Add(key, reader) } }
        | _ -> state, []

    let leaveSubscription channel state =
        let next = { state with subscribedChannel = None }

        match channel with
        | Some cid -> change cid (fun view -> { view with streams = Map.empty }) next
        | None -> next

    let private mergeMessage (message: GroupMessage) (view: ChannelView) =
        { view with
            messages = view.messages.Add(message.seq, message)
            snapshot =
                { view.snapshot with
                    latest_seq = max view.snapshot.latest_seq message.seq } }

    let private receiveMessage cid (message: GroupMessage) state =
        if desiredChannelSubscription state = Some cid then
            change
                cid
                (fun view ->
                    let caughtUp =
                        state.subscribedChannel = Some cid
                        && view.historyRequest.IsNone
                        && view.syncedThrough >= view.snapshot.latest_seq

                    { mergeMessage message view with
                        streams =
                            message.session_id
                            |> Option.map view.streams.Remove
                            |> Option.defaultValue view.streams
                        syncedThrough =
                            if caughtUp then
                                max view.syncedThrough message.seq
                            else
                                view.syncedThrough })
                state
        else
            state

    let private receiveHistory id (page: GroupHistory) state =
        match state.channels.TryFind page.group_id with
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
                            syncedThrough = max view.syncedThrough cursor })
                    state

            if cursor > view.syncedThrough then
                catchUp page.group_id next
            else
                next, []
        | _ -> state, []

    let private receiveDelta cid sessionId handle (text: string) state =
        let append (view: ChannelView) =
            if
                view.snapshot.members
                |> List.exists (fun m -> m.session_id = sessionId && canStream m)
            then
                let previous =
                    view.streams.TryFind sessionId
                    |> Option.defaultWith (fun () ->
                        { handle = handle
                          text = ClientText.ofString ""
                          utf8Bytes = 0L })

                let remaining = GroupLimits.maximumContentBytes - previous.utf8Bytes

                let suffix = UnicodeText.prefixUtf8Bytes remaining text

                if suffix = "" then
                    view
                else
                    { view with
                        streams =
                            view.streams.Add(
                                sessionId,
                                { handle = handle
                                  text = ClientText.append suffix previous.text
                                  utf8Bytes = previous.utf8Bytes + int64 (Encoding.UTF8.GetByteCount suffix) }
                            ) }
            else
                view

        if desiredChannelSubscription state = Some cid then
            change cid append state
        else
            state

    let private messageEntry (message: GroupMessage) =
        { id = message.id
          kind =
            match message.sender_kind with
            | GroupActorKind.User -> TranscriptKind.UserMessage
            | GroupActorKind.Agent -> TranscriptKind.AssistantMessage
            | GroupActorKind.System -> TranscriptKind.Notice
          summary = TranscriptSummary.plain ("@" + message.handle)
          text = message.content
          readFailed = false
          state = ItemState.Complete
          complete = true
          expanded = true }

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

    let private streamEntry id (stream: ChannelStream) text =
        { id = id
          kind = TranscriptKind.AssistantMessage
          summary = TranscriptSummary.plain ("@" + stream.handle)
          text = text
          readFailed = false
          state = ItemState.Streaming
          complete = false
          expanded = true }

    let tryStream (view: ChannelView) (entryId: string) =
        if entryId.StartsWith(streamPrefix, StringComparison.Ordinal) then
            view.streams.TryFind(entryId.Substring streamPrefix.Length)
        else
            None

    let tryEntry (view: ChannelView) includeBody entryId =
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

    let entries (view: ChannelView) =
        let entries, _ = historyEntries view.messages

        if view.streams.IsEmpty then
            entries
        else
            [ yield! entries
              for KeyValue(sid, stream) in
                  view.streams |> Seq.sortBy (fun (KeyValue(sid, stream)) -> stream.handle, sid) do
                  yield streamEntry (streamPrefix + sid) stream (ClientText.materialize stream.text) ]

    let eligible (member_: GroupMember) =
        not member_.muted
        && member_.state.IsSome
        && member_.state <> Some SessionRunState.Closed

    let canContinue (state: ClientSnapshot) (view: ChannelView) =
        state.connected
        && not view.snapshot.archived
        && List.exists eligible view.snapshot.members

    let continueGroup (state: ClientSnapshot) =
        match state.activeChannel with
        | Some view when canContinue state view ->
            let group = view.snapshot.group_id
            send group None (GroupRequest.Continue group) state
        | _ -> state, []

    let sendingPost cid (state: ClientSnapshot) =
        state.pending
        |> Map.exists (fun _ p -> p.target = cid && p.operation = ClientOperation.ChannelPost && not p.unconfirmed)

    let postReason (state: ClientSnapshot) (view: ChannelView) =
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
            @"(?<![\p{L}\p{N}_@/.-])@([a-zA-Z0-9][a-zA-Z0-9_-]{0,63})(?![\p{L}\p{N}_/-]|\.[a-zA-Z0-9])"
        )

    let target (view: ChannelView) note text =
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
            match members |> List.tryFind _.is_coordinator with
            | Some m when eligible m -> Ok GroupDispatch.Coordinator
            | Some m -> Error("Coordinator @" + m.handle + " is unavailable.")
            | None -> all ()

    let targetLabel view text =
        match target view false text with
        | Error reason -> reason
        | Ok GroupDispatch.NoteOnly -> "→ note"
        | Ok GroupDispatch.Coordinator -> "→ @" + (view.snapshot.members |> List.find _.is_coordinator).handle
        | Ok(GroupDispatch.All order) ->
            sprintf "→ @all (%d) · %s" (view.snapshot.members |> List.filter eligible |> List.length) order.key
        | Ok(GroupDispatch.Handles(names, order)) -> "→ @" + String.concat ", @" names + " · " + order.key

    let toggleOrder (state: ClientSnapshot) =
        match state.activeChannel with
        | Some view ->
            change
                view.snapshot.group_id
                (fun v ->
                    { v with
                        order =
                            if v.order = GroupOrder.Parallel then
                                GroupOrder.Serial
                            else
                                GroupOrder.Parallel })
                state,
            []
        | None -> state, []

    let toggleNote (state: ClientSnapshot) =
        match state.activeChannel with
        | Some view -> change view.snapshot.group_id (fun v -> { v with note = not v.note }) state, []
        | None -> state, []

    let post note (state: ClientSnapshot) =
        match state.activeChannel with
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
            | _, Error reason -> validationFailed ClientOperation.ChannelPost reason state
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
                |> ClientEditors.set (EditorKey.ChannelMessage cid) cleared
                |> ClientDrafts.track
                    id
                    (ActiveSurface.Channel cid)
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
                groupListError = Some reason }
        | _ -> state

    let disconnected (state: ClientSnapshot) =
        { state with
            subscribedChannel = None
            channels =
                state.channels
                |> Map.map (fun _ view ->
                    { view with
                        historyRequest = None
                        streams = Map.empty }) }

    let private delete cid (state: ClientSnapshot) =
        let state =
            settleQuestions cid (fun _ -> true) state |> clearAnswerErrors cid Set.empty

        let key = EditorKey.ChannelMessage cid
        let editor = state.interaction.editor key

        let state =
            if String.IsNullOrWhiteSpace editor.Text then
                state
            else
                let id, next = requestId state
                let reason = "The group was deleted. Draft preserved in Alerts."

                ClientDrafts.retain
                    id
                    (ActiveSurface.Channel cid)
                    editor
                    []
                    AdmissionState.NotSent
                    { next with
                        feedback =
                            ClientFeedback.report (localOwner cid ClientOperation.Recovery) id None reason next.feedback }

        let next =
            { state with
                channels = state.channels.Remove cid
                groupSummaries = List.filter (fun group -> group.group_id <> cid) state.groupSummaries
                deletedGroups = state.deletedGroups.Add cid
                subscribedChannel = state.subscribedChannel |> Option.filter ((<>) cid)
                channelReturn =
                    state.channelReturn
                    |> Option.filter (fun returning -> returning.channelId <> cid)
                interaction =
                    { state.interaction with
                        editors = state.interaction.editors.Remove key
                        readers = state.interaction.readers.Remove(ReaderKey.Channel cid) } }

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
                            feedback = ClientFeedback.resolve (requestOwner pending) current.feedback }
                | _ -> current)

        if state.active = ActiveSurface.Channel cid then
            let next =
                { next with
                    active = ActiveSurface.Session state.lastSession }

            match next.panel with
            | Some { state = PanelPage.Hub _ | PanelPage.GroupEditor _ } ->
                { next with
                    coveredPanels =
                        next.coveredPanels
                        |> List.filter (fun (panel, _) -> panel.name <> PanelKind.Question) }
                |> PanelRouter.evictClosed
            | _ -> PanelRouter.showConversation next
        else
            next

    let private closeDeletedDetail cid (state: ClientSnapshot) =
        let deleted (panel: ClientPanel) =
            match panel.state with
            | PanelPage.GroupEditor(ChannelDetail.ConfirmDelete(group, _) | ChannelDetail.Loading group)
            | PanelPage.GroupEditor(ChannelDetail.Edit { mode = GroupEditorMode.Manage { group_id = group } }) ->
                group = cid
            | _ -> false

        let next =
            { state with
                coveredPanels = state.coveredPanels |> List.filter (fst >> deleted >> not) }

        if next.panel |> Option.exists deleted then
            PanelRouter.pop next
        else
            PanelRouter.evictClosed next

    let subscriptionFailed cid (problem: ProtocolProblem) (state: ClientSnapshot) =
        if desiredChannelSubscription state <> Some cid then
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
                | Some { state = PanelPage.GroupEditor(ChannelDetail.Loading group) } when group = cid ->
                    PanelRouter.update
                        (fun panel ->
                            { panel with
                                notice = Some(PanelNotice.Attention problem.text) })
                        next
                | _ -> next

            let owner = subscriptionOwner cid

            let target =
                if next.active = ActiveSurface.Channel cid then
                    Some cid
                else
                    None

            let feedback =
                ClientFeedback.report owner (defaultArg problem.id cid) target problem.text next.feedback

            { next with
                feedback =
                    { feedback with
                        actionOwner = Some owner } },
            []

    let private saveSummary (snapshot: GroupSnapshot) (state: ClientSnapshot) =
        { state with
            groupSummaries =
                GroupSummary.ofSnapshot snapshot
                :: List.filter (fun group -> group.group_id <> snapshot.group_id) state.groupSummaries }

    let private reply id response (state: ClientSnapshot) =
        match state.pending.TryFind id with
        | Some pending ->
            let next =
                { state with
                    pending = state.pending.Remove id }

            let ownsPage = state.panel |> Option.exists (PanelRouter.matchesRequest pending id)
            let completed = PanelRouter.complete pending id next

            match pending.request, response with
            | Request.Group(_, GroupRequest.List cursor), GroupReply.Listed(summaries, nextCursor) ->
                let groups =
                    summaries
                    |> List.filter (fun group -> not (next.deletedGroups.Contains group.group_id))

                let previous = if cursor.IsSome then next.groupSummaries else []

                let groups =
                    match List.tryLast previous, groups with
                    | Some prior, first :: rest when prior.group_id = first.group_id ->
                        let merged =
                            { first with
                                handles = prior.handles @ first.handles }

                        List.take (previous.Length - 1) previous @ (merged :: rest)
                    | _ -> previous @ groups

                let next = { next with groupSummaries = groups }

                match nextCursor with
                | None -> next, []
                | Some cursor ->
                    let id, next = requestId next

                    sendBackground
                        next.selected
                        None
                        RequestContext.Default
                        (Request.Group(id, GroupRequest.List(Some cursor)))
                        next
            | _, GroupReply.History page -> receiveHistory id page completed
            | _, GroupReply.Posted message ->
                change
                    message.group_id
                    (mergeMessage message)
                    { completed with
                        drafts = completed.drafts.Remove id
                        feedback = ClientFeedback.resolve (requestOwner pending) completed.feedback },
                []
            | _, GroupReply.Deleted cid -> delete cid completed |> closeDeletedDetail cid, []
            | Request.Group(_, GroupRequest.Edit _), GroupReply.Saved snapshot when
                not (next.deletedGroups.Contains snapshot.group_id)
                ->
                let cid = snapshot.group_id
                // A subscribed group receives the current snapshot before the edit receipt.
                let next =
                    if next.subscribedChannel = Some cid then
                        next
                    else
                        applySnapshot snapshot next

                let saved = next.channels[cid].snapshot

                next
                |> saveSummary saved
                |> PanelRouter.reply pending id (fun panel ->
                    { panel with
                        request = None
                        notice = None
                        state = editorPanel saved })
                |> catchUp cid
            | Request.Group(_, (GroupRequest.Create _ | GroupRequest.CreateFromPreset _)), GroupReply.Saved snapshot when
                not (next.deletedGroups.Contains snapshot.group_id)
                ->
                let next = applySnapshot snapshot completed |> saveSummary snapshot

                if ownsPage then
                    show snapshot.group_id next |> catchUp snapshot.group_id
                else
                    next, []
            | _ -> completed, []
        | None -> state, []

    let receive notification (state: ClientSnapshot) =
        match notification with
        | Notification.Group(_, GroupReply.Subscribed(Some snapshot)) when
            desiredChannelSubscription state = Some snapshot.group_id
            ->
            let cid = snapshot.group_id

            let next =
                applySnapshot
                    snapshot
                    { state with
                        subscribedChannel = Some cid }

            match next.panel with
            | Some { state = PanelPage.GroupEditor(ChannelDetail.Loading group) } when group = cid ->
                show cid next |> catchUp cid
            | _ -> catchUp cid next
        | Notification.Group(_, GroupReply.Subscribed None) when (desiredChannelSubscription state).IsNone ->
            { state with subscribedChannel = None }, []
        | Notification.Group(id, response) -> reply id response state
        | Notification.GroupUpdated snapshot when state.channels.ContainsKey snapshot.group_id ->
            applySnapshot snapshot state, []
        | Notification.GroupDeleted cid -> delete cid state |> closeDeletedDetail cid, []
        | Notification.GroupMessage(cid, _, _, message) -> receiveMessage cid message state, []
        | Notification.GroupDelta(cid, sid, handle, text) -> receiveDelta cid sid handle text state, []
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
                                        m) } })
            (settleQuestions cid ((=) (sid, question)) state)
