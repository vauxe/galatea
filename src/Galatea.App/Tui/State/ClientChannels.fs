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
        { snapshot = snapshot
          messages = Map.empty
          streams = Map.empty
          syncedThrough = 0L
          historyRequest = None
          sender = None }

    let private change cid transform (state: ClientSnapshot) =
        match state.channels.TryFind cid with
        | Some view ->
            { state with
                channels = state.channels.Add(cid, transform view) }
        | None -> state

    let private canStream (member_: ChannelMember) =
        member_.actor_kind = ChannelActorKind.Session
        && not member_.muted
        && match member_.state with
           | Some SessionRunState.Running -> true
           | Some SessionRunState.Waiting -> member_.question.IsNone
           | _ -> false

    let applySnapshot (snapshot: ChannelSnapshot) (state: ClientSnapshot) =
        let cid = snapshot.channel_id

        let view =
            state.channels.TryFind cid |> Option.defaultWith (fun () -> empty snapshot)

        let streams =
            snapshot.members
            |> List.filter canStream
            |> List.choose (fun member_ ->
                view.streams.TryFind member_.actor_id
                |> Option.map (fun stream -> member_.actor_id, stream))
            |> Map.ofList

        { state with
            channels =
                state.channels.Add(
                    cid,
                    { view with
                        snapshot =
                            { snapshot with
                                latest_seq = max view.snapshot.latest_seq snapshot.latest_seq }
                        streams = streams }
                ) }

    let private send cid scope operation state =
        let id, next = requestId state
        sendAs cid scope RequestContext.Default (Request.Channel(id, operation)) next

    let manage operation (state: ClientSnapshot) =
        send state.selected (state.panel |> Option.map _.scope) operation state

    let list cursor (state: ClientSnapshot) =
        let browser =
            (Option.toList state.panel @ List.map fst state.coveredPanels)
            |> List.tryFind (fun panel -> panel.name = PanelKind.Channels)

        match browser with
        | Some panel -> send panel.owner (Some panel.scope) (ChannelRequest.List(cursor, 16)) state
        | None -> state, []

    let catchUp cid (state: ClientSnapshot) =
        match state.channels.TryFind cid with
        | Some view when
            state.connected
            && desiredChannelSubscription state = Some cid
            && view.historyRequest.IsNone
            && view.syncedThrough < view.snapshot.latest_seq
            ->
            let id, next = requestId state
            let next = change cid (fun view -> { view with historyRequest = Some id }) next

            sendBackground
                cid
                None
                RequestContext.Default
                (Request.Channel(id, ChannelRequest.History(cid, view.syncedThrough, 16)))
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
            channelQuestion = None
            feedback =
                { state.feedback with
                    progress = None
                    actionOwner = None } }
        |> ClientPanels.showConversation

    let openChannel cid (state: ClientSnapshot) =
        if state.channels.ContainsKey cid then
            let next, effects = show cid state |> catchUp cid

            match channelQuestions next with
            | (_, _, question) :: _ -> ClientPanels.switch (PanelState.Question(Some question)) next, effects
            | [] -> next, effects
        else
            state, []

    let openSession sid (state: ClientSnapshot) =
        match state.activeChannel with
        | Some view when
            view.snapshot.members
            |> List.exists (fun m -> m.actor_kind = ChannelActorKind.Session && m.actor_id = sid)
            ->
            let cid = view.snapshot.channel_id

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

    let private mergeMessage (message: ChannelMessage) (view: ChannelView) =
        { view with
            messages = view.messages.Add(message.seq, message)
            snapshot =
                { view.snapshot with
                    latest_seq = max view.snapshot.latest_seq message.seq } }

    let private receiveMessage cid session (message: ChannelMessage) state =
        if desiredChannelSubscription state = Some cid then
            change
                cid
                (fun view ->
                    let caughtUp =
                        state.subscribedChannel = Some cid
                        && view.historyRequest.IsNone
                        && view.syncedThrough >= view.snapshot.latest_seq

                    { mergeMessage message view with
                        streams = session |> Option.map view.streams.Remove |> Option.defaultValue view.streams
                        syncedThrough =
                            if caughtUp then
                                max view.syncedThrough message.seq
                            else
                                view.syncedThrough })
                state
        else
            state

    let private receiveHistory id (page: ChannelHistory) state =
        match state.channels.TryFind page.channel_id with
        | Some view when view.historyRequest = Some id ->
            let cursor =
                page.next_after
                |> Option.orElseWith (fun () -> page.messages |> List.tryLast |> Option.map _.seq)
                |> Option.defaultValue view.syncedThrough

            let next =
                change
                    page.channel_id
                    (fun view ->
                        { List.fold (fun current message -> mergeMessage message current) view page.messages with
                            historyRequest = None
                            syncedThrough = max view.syncedThrough cursor })
                    state

            if cursor > view.syncedThrough then
                catchUp page.channel_id next
            else
                next, []
        | _ -> state, []

    let private receiveDelta cid sid handle (text: string) state =
        let append (view: ChannelView) =
            if view.snapshot.members |> List.exists (fun m -> m.actor_id = sid && canStream m) then
                let previous =
                    view.streams.TryFind sid
                    |> Option.defaultWith (fun () ->
                        { handle = handle
                          text = ClientText.ofString ""
                          utf8Bytes = 0L })

                let remaining = ChannelLimits.maximumContentBytes - previous.utf8Bytes

                let suffix = UnicodeText.prefixUtf8Bytes remaining text

                if suffix = "" then
                    view
                else
                    { view with
                        streams =
                            view.streams.Add(
                                sid,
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

    let private messageEntry (message: ChannelMessage) =
        { id = message.id
          kind =
            match message.sender_kind with
            | ChannelActorKind.Human -> TranscriptKind.UserMessage
            | ChannelActorKind.Session -> TranscriptKind.AssistantMessage
            | ChannelActorKind.System -> TranscriptKind.Notice
          summary = TranscriptSummary.plain ("@" + message.handle)
          text = message.content
          readFailed = false
          state = ItemState.Complete
          complete = true
          expanded = true }

    let private history =
        ConditionalWeakTable<Map<int64, ChannelMessage>, TranscriptEntry list * Lazy<Map<string, TranscriptEntry>>>()

    let private historyEntries messages =
        history.GetValue(
            messages,
            fun source ->
                let entries = Map.values source |> Seq.map messageEntry |> List.ofSeq
                entries, lazy (entries |> List.map (fun entry -> entry.id, entry) |> Map.ofList)
        )

    let private streamPrefix = "channel-stream:"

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

    let humans (view: ChannelView) =
        view.snapshot.members
        |> List.choose (fun m ->
            if m.actor_kind = ChannelActorKind.Human then
                Some m.handle
            else
                None)

    let sender view =
        let names = humans view

        view.sender
        |> Option.filter (fun handle -> List.contains handle names)
        |> Option.orElse (List.tryHead names)

    let selectSender handle (state: ClientSnapshot) =
        match state.activeChannel with
        | Some view when List.contains handle (humans view) ->
            change view.snapshot.channel_id (fun view -> { view with sender = Some handle }) state, []
        | _ -> state, []

    let postReason (state: ClientSnapshot) (view: ChannelView) =
        if view.snapshot.archived then
            Some "This channel is archived."
        elif view.snapshot.kind = ChannelKind.Dm && view.snapshot.members.Length <> 2 then
            Some "This DM needs both members."
        elif (humans view).IsEmpty then
            Some "Add a human member to send messages."
        elif not state.connected then
            Some "Reconnect to send."
        elif
            state.pending
            |> Map.exists (fun _ pending ->
                match pending.request with
                | Request.Channel(_, ChannelRequest.Post(cid, _, _)) -> cid = view.snapshot.channel_id
                | _ -> false)
        then
            Some "A channel message is awaiting confirmation."
        else
            None

    let post (state: ClientSnapshot) =
        match state.activeChannel with
        | None -> state, []
        | Some view ->
            let editor = composerEditor state
            let text = editor.Text

            let reason =
                postReason state view
                |> Option.orElseWith (fun () ->
                    if int64 (Encoding.UTF8.GetByteCount text) > ChannelLimits.maximumContentBytes then
                        Some "Channel messages must be at most 16 KiB of UTF-8."
                    else
                        None)

            match reason with
            | Some reason -> validationFailed ClientOperation.ChannelPost reason state
            | None when String.IsNullOrWhiteSpace text -> state, []
            | None ->
                let cid = view.snapshot.channel_id
                let handle = if (humans view).Length = 1 then None else sender view
                let id, next = requestId state

                let next, effects =
                    sendAs
                        cid
                        None
                        RequestContext.Default
                        (Request.Channel(id, ChannelRequest.Post(cid, handle, text)))
                        next

                let cleared = editor.Replace ""

                next
                |> ClientEditors.set (EditorKey.ChannelMessage cid) cleared
                |> ClientDrafts.track
                    id
                    (ActiveSurface.Channel cid)
                    (SubmittedPrompt.Editor(editor, Some cleared.Version, [])),
                effects

    let fail id request state =
        match request with
        | ChannelRequest.History(cid, _, _) ->
            change
                cid
                (fun view ->
                    if view.historyRequest = Some id then
                        { view with historyRequest = None }
                    else
                        view)
                state
        | ChannelRequest.Post _ -> ClientDrafts.recover id AdmissionState.Refused state
        | _ -> state

    let disconnected pending (state: ClientSnapshot) =
        let next =
            { state with
                subscribedChannel = None
                channels =
                    state.channels
                    |> Map.map (fun _ view ->
                        { view with
                            historyRequest = None
                            streams = Map.empty }) }

        (next, pending)
        ||> Map.fold (fun current id pending ->
            match pending.request with
            | Request.Channel(_, ChannelRequest.Post(cid, _, _)) ->
                let reason = "Connection dropped before the channel post was confirmed."

                let next =
                    { current with
                        feedback = ClientFeedback.report (requestOwner pending) id (Some cid) reason current.feedback }

                ClientDrafts.recover id AdmissionState.Unknown next
            | _ -> current)

    let private updateLists transform state =
        ClientPanels.map
            (fun panel ->
                match panel.state with
                | PanelState.Channels browser ->
                    { panel with
                        state = PanelState.Channels(transform browser) }
                | _ -> panel)
            state

    let private delete cid (state: ClientSnapshot) =
        let key = EditorKey.ChannelMessage cid
        let editor = state.interaction.editor key

        let state =
            if String.IsNullOrWhiteSpace editor.Text then
                state
            else
                let id, next = requestId state
                let reason = "The channel was deleted. Draft preserved in Alerts."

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
                subscribedChannel = state.subscribedChannel |> Option.filter ((<>) cid)
                channelReturn =
                    state.channelReturn
                    |> Option.filter (fun returning -> returning.channelId <> cid)
                interaction =
                    { state.interaction with
                        editors = state.interaction.editors.Remove key
                        readers = state.interaction.readers.Remove(ReaderKey.Channel cid) } }
            |> updateLists (fun browser ->
                { browser with
                    ids = List.filter ((<>) cid) browser.ids })

        if state.active = ActiveSurface.Channel cid then
            let next =
                { next with
                    active = ActiveSurface.Session state.lastSession
                    channelQuestion = None }

            match next.panel with
            | Some { state = PanelState.Channels _ | PanelState.ChannelDetail _ } ->
                { next with
                    coveredPanels =
                        next.coveredPanels
                        |> List.filter (fun (panel, _) ->
                            panel.name <> PanelKind.Question && panel.name <> PanelKind.Reference) }
                |> ClientPanels.evictClosedReaders
            | _ -> ClientPanels.showConversation next
        else
            next

    let subscriptionFailed cid (problem: ProtocolProblem) (state: ClientSnapshot) =
        if desiredChannelSubscription state <> Some cid then
            state, []
        else
            let refused = problem.code = ProblemCode.Refused
            let next = if refused then delete cid state else state
            let owner = operationOwner cid ClientOperation.ChannelSubscription
            let target = if refused then None else Some cid

            let feedback =
                ClientFeedback.report owner (defaultArg problem.id cid) target problem.text next.feedback

            { next with
                feedback =
                    { feedback with
                        actionOwner = Some owner } },
            []

    let closeDeletedDetail cid state =
        let closeManage state =
            match state.panel with
            | Some { state = PanelState.ChannelDetail(ChannelDetail.Manage snapshot) } when snapshot.channel_id = cid ->
                ClientPanels.pop state
            | _ -> state

        match state.panel with
        | Some { state = PanelState.ChannelDetail(ChannelDetail.ConfirmDelete channel) } when channel = cid ->
            ClientPanels.pop state |> closeManage
        | _ -> closeManage state

    let private reply id response (state: ClientSnapshot) =
        match state.pending.TryFind id with
        | Some pending ->
            let next =
                { state with
                    pending = state.pending.Remove id }

            let ownsPage = state.panel |> Option.exists (ClientPanels.matchesRequest pending id)
            let completed = ClientPanels.complete pending id next

            match pending.request, response with
            | Request.Channel(_, ChannelRequest.List(cursor, _)), ChannelReply.Listed(snapshots, after) ->
                let next =
                    List.fold (fun state snapshot -> applySnapshot snapshot state) next snapshots

                ClientPanels.reply
                    pending
                    id
                    (fun panel ->
                        match panel.state with
                        | PanelState.Channels browser ->
                            let prior = if cursor.IsSome then browser.ids else []

                            { panel with
                                state =
                                    PanelState.Channels
                                        { ids =
                                            List.distinct (
                                                prior
                                                @ List.map
                                                    (fun (snapshot: ChannelSnapshot) -> snapshot.channel_id)
                                                    snapshots
                                            )
                                          next = after }
                                request = None
                                notice = None }
                        | _ -> panel)
                    next,
                []
            | _, ChannelReply.History page -> receiveHistory id page completed
            | _, ChannelReply.Posted message ->
                change
                    message.channel_id
                    (mergeMessage message)
                    { completed with
                        drafts = completed.drafts.Remove id },
                []
            | _, ChannelReply.Deleted cid ->
                let finished = delete cid completed

                (if ownsPage then
                     closeDeletedDetail cid finished
                 else
                     finished),
                []
            | Request.Channel(_, ChannelRequest.Update(_, None, None, None, Some _)), ChannelReply.Updated snapshot ->
                applySnapshot snapshot next
                |> ClientPanels.reply pending id (fun panel ->
                    match panel.state with
                    | PanelState.ChannelDetail(ChannelDetail.Manage baseline) ->
                        { panel with
                            request = None
                            notice = None
                            state =
                                PanelState.ChannelDetail(
                                    ChannelDetail.Manage
                                        { baseline with
                                            coordinator = snapshot.coordinator }
                                ) }
                    | _ -> panel)
                |> catchUp snapshot.channel_id
            | _, ChannelReply.Found snapshot
            | _, ChannelReply.Updated snapshot ->
                applySnapshot snapshot next
                |> ClientPanels.reply pending id (fun panel ->
                    { panel with
                        request = None
                        notice = None
                        state = PanelState.ChannelDetail(ChannelDetail.Manage snapshot) }
                    |> DetailForms.seedValues (DetailForms.channelSeed (Some snapshot)))
                |> catchUp snapshot.channel_id
            | _, ChannelReply.Created snapshot
            | _, ChannelReply.MemberAdded snapshot
            | _, ChannelReply.MemberRemoved snapshot
            | _, ChannelReply.Muted snapshot ->
                let next = applySnapshot snapshot completed

                let next =
                    match response with
                    | ChannelReply.Created _ ->
                        (if ownsPage then ClientPanels.pop next else next)
                        |> updateLists (fun browser ->
                            { browser with
                                ids = List.distinct (snapshot.channel_id :: browser.ids) })
                    | ChannelReply.MemberAdded _ when ownsPage ->
                        match state.panel |> Option.map _.state with
                        | Some(PanelState.ChannelDetail(ChannelDetail.Add _)) -> ClientPanels.pop next
                        | _ -> next
                    | _ -> next

                catchUp snapshot.channel_id next
            | _ -> completed, []
        | None -> state, []

    let receive notification (state: ClientSnapshot) =
        match notification with
        | Notification.Channel(_, ChannelReply.Subscribed snapshot) when
            Option.map (fun (value: ChannelSnapshot) -> value.channel_id) snapshot = desiredChannelSubscription state
            ->
            match snapshot with
            | Some value ->
                let next =
                    applySnapshot
                        value
                        { state with
                            subscribedChannel = Some value.channel_id }

                catchUp value.channel_id next
            | None -> { state with subscribedChannel = None }, []
        | Notification.Channel(id, response) -> reply id response state
        | Notification.ChannelUpdated snapshot ->
            if state.channels.ContainsKey snapshot.channel_id then
                applySnapshot snapshot state, []
            else
                state, []
        | Notification.ChannelDeleted cid ->
            let next = delete cid state

            match next.panel with
            | Some { state = PanelState.ChannelDetail(ChannelDetail.ConfirmDelete channel) } when channel = cid ->
                closeDeletedDetail cid next, []
            | _ -> next, []
        | Notification.ChannelMessage(cid, session, _, message) -> receiveMessage cid session message state, []
        | Notification.ChannelDelta(cid, sid, handle, text) -> receiveDelta cid sid handle text state, []
        | _ -> state, []

    let cancelMember sid (state: ClientSnapshot) =
        let current =
            state.activeChannel
            |> Option.exists (fun view ->
                view.snapshot.members
                |> List.exists (fun member_ ->
                    member_.actor_id = sid
                    && member_.actor_kind = ChannelActorKind.Session
                    && (member_.state = Some SessionRunState.Running || member_.question.IsSome)))

        let pending =
            state.pending
            |> Map.exists (fun _ pending ->
                match pending.request with
                | Request.Control(_, ControlRequest.Cancel session) -> session = sid
                | _ -> false)

        if current && not pending then
            let id, next = requestId state

            sendAs
                state.active.target
                None
                RequestContext.ChannelCancel
                (Request.Control(id, ControlRequest.Cancel sid))
                next
        else
            state, []

    let cancelRunning (state: ClientSnapshot) =
        ((state, []), runningChannelMembers state)
        ||> List.fold (fun (state, effects) sid ->
            let next, sent = cancelMember sid state
            next, effects @ sent)

    let questions (state: ClientSnapshot) =
        let pending =
            state.pending
            |> Map.values
            |> Seq.choose (fun pending ->
                match pending.request with
                | Request.Answer(_, session, question, _) -> Some(session, question)
                | _ -> None)
            |> Set.ofSeq

        channelQuestions state
        |> List.filter (fun (sid, _, question) -> not (pending.Contains(sid, question.id)))

    let currentQuestion state =
        let waiting = questions state

        waiting
        |> List.tryFind (fun (sid, _, _) -> state.channelQuestion = Some sid)
        |> Option.orElseWith (fun () -> List.tryHead waiting)

    let stepQuestion delta (state: ClientSnapshot) =
        let waiting = questions state

        match currentQuestion state with
        | Some(sid, _, _) ->
            let index = waiting |> List.findIndex (fun (id, _, _) -> id = sid)
            let id, _, _ = waiting[(index + delta + waiting.Length) % waiting.Length]
            { state with channelQuestion = Some id }, []
        | None -> state, []

    let reconcileQuestion before (state: ClientSnapshot) =
        match state.activeChannel with
        | None -> state
        | Some _ ->
            let current = currentQuestion state

            match state.panel, current with
            | Some { state = PanelState.Question prior }, Some(sid, _, question) ->
                { state with
                    channelQuestion = Some sid
                    interaction =
                        { state.interaction with
                            focusIntent =
                                if prior <> Some question then
                                    FocusIntent.PanelOpened PanelKind.Question
                                else
                                    state.interaction.focusIntent } }
                |> ClientPanels.update (fun panel ->
                    { panel with
                        state = PanelState.Question(Some question) })
            | Some { state = PanelState.Question _ }, None when not (hasQuestions state) ->
                ClientPanels.pop { state with channelQuestion = None }
            | Some { state = PanelState.Question _ }, None ->
                ClientPanels.update
                    (fun panel ->
                        { panel with
                            state = PanelState.Question None })
                    state
            | None, _ ->
                let incoming =
                    if before.active <> state.active then
                        current
                    else
                        let previous = channelQuestions before

                        questions state
                        |> List.tryFind (fun (sid, _, question) ->
                            previous
                            |> List.exists (fun (id, _, old) -> sid = id && old.id = question.id)
                            |> not)

                match incoming with
                | Some(sid, _, question) ->
                    ClientPanels.openPanel
                        (PanelState.Question(Some question))
                        { state with
                            channelQuestion = Some sid }
                | None -> state
            | _ -> state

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
                                        m.actor_id = sid && (m.question |> Option.exists (fun q -> q.id = question))
                                    then
                                        { m with question = None }
                                    else
                                        m) } })
            state
