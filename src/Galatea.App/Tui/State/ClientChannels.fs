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
          historyRequest = None }

    let private change cid transform (state: ClientSnapshot) =
        { state with
            channels = state.channels |> Map.change cid (Option.map transform) }

    let private canStream (member_: RoomMember) =
        not member_.muted
        && member_.turn_active = Some true
        && match member_.state with
           | Some(SessionRunState.Running | SessionRunState.Waiting) -> true
           | _ -> false

    let private settleQuestions cid settled (state: ClientSnapshot) =
        let keep room sid question =
            room <> cid || not (settled (sid, question))

        { state with
            roomAnswerOptions =
                state.roomAnswerOptions
                |> Map.filter (fun (room, sid, question) _ -> keep room sid question)
            pending =
                state.pending
                |> Map.filter (fun _ pending ->
                    match pending.context, pending.request with
                    | RequestContext.ChannelAnswer room, Request.AnswerPayload(sid, question, _) ->
                        keep room sid question
                    | _ -> true)
            interaction =
                { state.interaction with
                    editors =
                        state.interaction.editors
                        |> Map.filter (fun key _ ->
                            match key with
                            | EditorKey.RoomAnswer(room, sid, question) -> keep room sid question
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

    let private mergeSnapshot (snapshot: RoomSnapshot) (state: ClientSnapshot) =
        let members =
            snapshot.members
            |> List.map (fun m ->
                if m.turn_active = Some true then
                    m
                else
                    { m with question = None })

        let snapshot = { snapshot with members = members }
        let cid = snapshot.room_id

        let view =
            state.channels.TryFind cid |> Option.defaultWith (fun () -> empty snapshot)

        let streamingMembers =
            snapshot.members |> List.filter canStream |> List.map _.member_id |> Set.ofList

        let questions members =
            members
            |> List.choose (fun (member_: RoomMember) ->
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
        let summary = RoomSummary.ofSnapshot snapshot

        { state with
            roomSummaries =
                state.roomSummaries
                |> List.map (fun room -> if room.room_id = cid then summary else room)
            channels =
                state.channels.Add(
                    cid,
                    { view with
                        snapshot =
                            { snapshot with
                                latest_seq = max view.snapshot.latest_seq snapshot.latest_seq }
                        streams =
                            view.streams
                            |> Map.filter (fun memberId _ -> streamingMembers.Contains memberId) }
                ) }

    let private applySnapshot (snapshot: RoomSnapshot) (state: ClientSnapshot) =
        if state.deletedRooms.Contains snapshot.room_id then
            state
        else
            mergeSnapshot snapshot state

    let private send cid scope operation state =
        let id, next = requestId state
        sendAs cid scope RequestContext.Default (Request.Room(id, operation)) next

    let manage operation (state: ClientSnapshot) =
        send state.selected (state.panel |> Option.map _.scope) operation state

    let roomListPending (state: ClientSnapshot) =
        state.pending
        |> Map.exists (fun _ pending ->
            match pending.request with
            | Request.Room(_, RoomRequest.List) -> true
            | _ -> false)

    let list (state: ClientSnapshot) =
        let needsRooms (panel: ClientPanel) =
            panel.sessions |> Option.exists (fun browser -> not browser.attentionOnly)

        if
            state.connected
            && ClientPanels.exists needsRooms state
            && not (roomListPending state)
        then
            let id, next = requestId state
            let next = { next with roomListError = None }
            sendBackground state.selected None RequestContext.Default (Request.Room(id, RoomRequest.List)) next
        else
            state, []

    let matchingRooms (query: string) (rooms: RoomSummary list) =
        let matches (text: string) =
            text.Contains(query, StringComparison.OrdinalIgnoreCase)

        rooms
        |> List.filter (fun room -> matches room.title || matches room.room_id || List.exists matches room.handles)
        |> List.sortBy (fun room -> -room.updated_at, room.room_id)

    let private catchUp cid (state: ClientSnapshot) =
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
                (Request.Room(id, RoomRequest.History(cid, Some view.syncedThrough)))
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

    let private subscriptionOwner cid =
        operationOwner cid ClientOperation.ChannelSubscription

    let private seedEditor snapshot =
        DetailForms.seedValues (DetailForms.channelSeed snapshot)

    let private editorPanel snapshot =
        PanelState.ChannelDetail(ChannelDetail.Edit(RoomEditor.Empty(RoomEditorMode.Manage snapshot)))

    let manageRoom (view: ChannelView) state =
        state
        |> ClientPanels.openPanel (editorPanel view.snapshot)
        |> ClientPanels.update (seedEditor view.snapshot),
        []

    let openChannel cid (state: ClientSnapshot) =
        if state.channels.ContainsKey cid then
            show cid state |> catchUp cid
        elif state.connected && not (state.deletedRooms.Contains cid) then
            { state with
                channelOpenVersion = state.channelOpenVersion + 1L }
            |> ClientPanels.openPanel (PanelState.ChannelDetail(ChannelDetail.Loading cid)),
            []
        else
            state, []

    let openSession sid (state: ClientSnapshot) =
        match state.activeChannel with
        | Some view when view.snapshot.members |> List.exists (fun m -> m.session_id = sid) ->
            let cid = view.snapshot.room_id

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

    let private mergeMessage (message: RoomMessage) (view: ChannelView) =
        { view with
            messages = view.messages.Add(message.seq, message)
            snapshot =
                { view.snapshot with
                    latest_seq = max view.snapshot.latest_seq message.seq } }

    let private receiveMessage cid (message: RoomMessage) state =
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
                            message.member_id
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

    let private receiveHistory id (page: RoomHistory) state =
        match state.channels.TryFind page.room_id with
        | Some view when view.historyRequest = Some id ->
            let cursor =
                page.next_after
                |> Option.orElseWith (fun () -> page.messages |> List.tryLast |> Option.map _.seq)
                |> Option.defaultValue view.syncedThrough

            let next =
                change
                    page.room_id
                    (fun view ->
                        { List.fold (fun current message -> mergeMessage message current) view page.messages with
                            historyRequest = None
                            syncedThrough = max view.syncedThrough cursor })
                    state

            if cursor > view.syncedThrough then
                catchUp page.room_id next
            else
                next, []
        | _ -> state, []

    let private receiveDelta cid memberId handle (text: string) state =
        let append (view: ChannelView) =
            if
                view.snapshot.members
                |> List.exists (fun m -> m.member_id = memberId && canStream m)
            then
                let previous =
                    view.streams.TryFind memberId
                    |> Option.defaultWith (fun () ->
                        { handle = handle
                          text = ClientText.ofString ""
                          utf8Bytes = 0L })

                let remaining = RoomLimits.maximumContentBytes - previous.utf8Bytes

                let suffix = UnicodeText.prefixUtf8Bytes remaining text

                if suffix = "" then
                    view
                else
                    { view with
                        streams =
                            view.streams.Add(
                                memberId,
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

    let private messageEntry (message: RoomMessage) =
        { id = message.id
          kind =
            match message.sender_kind with
            | RoomActorKind.User -> TranscriptKind.UserMessage
            | RoomActorKind.Agent -> TranscriptKind.AssistantMessage
            | RoomActorKind.System -> TranscriptKind.Notice
          summary = TranscriptSummary.plain ("@" + message.handle)
          text = message.content
          readFailed = false
          state = ItemState.Complete
          complete = true
          expanded = true }

    let private history =
        ConditionalWeakTable<Map<int64, RoomMessage>, TranscriptEntry list * Lazy<Map<string, TranscriptEntry>>>()

    let private historyEntries messages =
        history.GetValue(
            messages,
            fun source ->
                let entries = Map.values source |> Seq.map messageEntry |> List.ofSeq
                entries, lazy (entries |> List.map (fun entry -> entry.id, entry) |> Map.ofList)
        )

    let private streamPrefix = "room-stream:"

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

    let eligible (member_: RoomMember) =
        not member_.muted
        && member_.state.IsSome
        && member_.state <> Some SessionRunState.Closed

    let canContinue (state: ClientSnapshot) (view: ChannelView) =
        state.connected
        && view.snapshot.mode = RoomMode.Banter
        && not view.snapshot.archived
        && List.exists eligible view.snapshot.members
        && not (
            view.snapshot.members
            |> List.exists (fun member_ -> member_.turn_active = Some true || member_.pending_wakes > 0)
        )
        && not (
            state.pending
            |> Map.exists (fun _ pending ->
                match pending.request with
                | Request.Room(_, (RoomRequest.Continue id | RoomRequest.Post(id, _, _))) -> id = view.snapshot.room_id
                | _ -> false)
        )

    let continueRoom (state: ClientSnapshot) =
        match state.activeChannel with
        | Some view when canContinue state view ->
            let room = view.snapshot.room_id
            send room None (RoomRequest.Continue room) state
        | _ -> state, []

    let postReason (state: ClientSnapshot) (view: ChannelView) =
        if view.snapshot.archived then
            Some "This room is archived."
        elif not state.connected then
            Some "Reconnect to send."
        elif
            state.pending
            |> Map.exists (fun _ pending ->
                match pending.request with
                | Request.Room(_, RoomRequest.Post(cid, _, _)) -> cid = view.snapshot.room_id
                | _ -> false)
        then
            Some "A room message is awaiting confirmation."
        else
            None

    let post intent (state: ClientSnapshot) =
        match state.activeChannel with
        | None -> state, []
        | Some view ->
            let editor = composerEditor state
            let text = editor.Text

            let reason =
                postReason state view
                |> Option.orElseWith (fun () ->
                    if int64 (Encoding.UTF8.GetByteCount text) > RoomLimits.maximumContentBytes then
                        Some "Room messages must be at most 16 KiB of UTF-8."
                    else
                        None)

            match reason with
            | Some reason -> validationFailed ClientOperation.ChannelPost reason state
            | None when String.IsNullOrWhiteSpace text -> state, []
            | None ->
                let cid = view.snapshot.room_id
                let id, next = requestId state

                let next, effects =
                    sendAs cid None RequestContext.Default (Request.Room(id, RoomRequest.Post(cid, text, intent))) next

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
        | RoomRequest.History(cid, _) ->
            change
                cid
                (fun view ->
                    if view.historyRequest = Some id then
                        { view with historyRequest = None }
                    else
                        view)
                state
        | RoomRequest.Post _ -> ClientDrafts.recover id AdmissionState.Refused state
        | RoomRequest.List ->
            { state with
                roomListError = Some reason }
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
                let reason = "The room was deleted. Draft preserved in Alerts."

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
                roomSummaries = List.filter (fun room -> room.room_id <> cid) state.roomSummaries
                deletedRooms = state.deletedRooms.Add cid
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
                | Request.Room(_, RoomRequest.Post(room, _, _)) when room = cid ->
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
                    active = ActiveSurface.Session state.lastSession
                    channelQuestion = None }

            match next.panel with
            | Some { state = PanelState.Workspace _ | PanelState.ChannelDetail _ } ->
                { next with
                    coveredPanels =
                        next.coveredPanels
                        |> List.filter (fun (panel, _) ->
                            panel.name <> PanelKind.Question && panel.name <> PanelKind.Reference) }
                |> ClientPanels.evictClosedReaders
            | _ -> ClientPanels.showConversation next
        else
            next

    let private closeDeletedDetail cid (state: ClientSnapshot) =
        let deleted (panel: ClientPanel) =
            match panel.state with
            | PanelState.ChannelDetail(ChannelDetail.ConfirmDelete(room, _) | ChannelDetail.Loading room)
            | PanelState.ChannelDetail(ChannelDetail.Edit { mode = RoomEditorMode.Manage { room_id = room } }) ->
                room = cid
            | _ -> false

        let next =
            { state with
                coveredPanels = state.coveredPanels |> List.filter (fst >> deleted >> not) }

        if next.panel |> Option.exists deleted then
            ClientPanels.pop next
        else
            ClientPanels.evictClosedReaders next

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
                | Some { state = PanelState.ChannelDetail(ChannelDetail.Loading room) } when room = cid ->
                    ClientPanels.update
                        (fun panel ->
                            { panel with
                                notice = Some problem.text })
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

    let private saveSummary (snapshot: RoomSnapshot) (state: ClientSnapshot) =
        { state with
            roomSummaries =
                RoomSummary.ofSnapshot snapshot
                :: List.filter (fun room -> room.room_id <> snapshot.room_id) state.roomSummaries }

    let private reply id response (state: ClientSnapshot) =
        match state.pending.TryFind id with
        | Some pending ->
            let next =
                { state with
                    pending = state.pending.Remove id }

            let ownsPage = state.panel |> Option.exists (ClientPanels.matchesRequest pending id)
            let completed = ClientPanels.complete pending id next

            match pending.request, response with
            | Request.Room(_, RoomRequest.List), RoomReply.Listed summaries ->
                let rooms =
                    summaries
                    |> List.filter (fun room -> not (next.deletedRooms.Contains room.room_id))

                { next with roomSummaries = rooms }, []
            | _, RoomReply.History page -> receiveHistory id page completed
            | _, RoomReply.Posted message ->
                change
                    message.room_id
                    (mergeMessage message)
                    { completed with
                        drafts = completed.drafts.Remove id
                        feedback = ClientFeedback.resolve (requestOwner pending) completed.feedback },
                []
            | _, RoomReply.Deleted cid -> delete cid completed |> closeDeletedDetail cid, []
            | Request.Room(_, RoomRequest.Edit _), RoomReply.Saved snapshot when
                not (next.deletedRooms.Contains snapshot.room_id)
                ->
                let cid = snapshot.room_id
                // A subscribed room receives the current snapshot before the edit receipt.
                let next =
                    if next.subscribedChannel = Some cid then
                        next
                    else
                        applySnapshot snapshot next

                let saved = next.channels[cid].snapshot

                next
                |> saveSummary saved
                |> ClientPanels.reply pending id (fun panel ->
                    seedEditor
                        saved
                        { panel with
                            request = None
                            notice = None
                            state = editorPanel saved })
                |> catchUp cid
            | Request.Room(_, RoomRequest.Create _), RoomReply.Saved snapshot when
                not (next.deletedRooms.Contains snapshot.room_id)
                ->
                let next = applySnapshot snapshot completed |> saveSummary snapshot

                if ownsPage then
                    show snapshot.room_id next |> catchUp snapshot.room_id
                else
                    next, []
            | _ -> completed, []
        | None -> state, []

    let receive notification (state: ClientSnapshot) =
        match notification with
        | Notification.Room(_, RoomReply.Subscribed(Some snapshot)) when
            desiredChannelSubscription state = Some snapshot.room_id
            ->
            let cid = snapshot.room_id

            let next =
                applySnapshot
                    snapshot
                    { state with
                        subscribedChannel = Some cid }

            match next.panel with
            | Some { state = PanelState.ChannelDetail(ChannelDetail.Loading room) } when room = cid ->
                show cid next |> catchUp cid
            | _ -> catchUp cid next
        | Notification.Room(_, RoomReply.Subscribed None) when (desiredChannelSubscription state).IsNone ->
            { state with subscribedChannel = None }, []
        | Notification.Room(id, response) -> reply id response state
        | Notification.RoomUpdated snapshot when state.channels.ContainsKey snapshot.room_id ->
            applySnapshot snapshot state, []
        | Notification.RoomDeleted cid -> delete cid state |> closeDeletedDetail cid, []
        | Notification.RoomMessage(cid, _, _, message) -> receiveMessage cid message state, []
        | Notification.RoomDelta(cid, sid, handle, text) -> receiveDelta cid sid handle text state, []
        | _ -> state, []

    let questions = channelQuestions

    let currentQuestion (state: ClientSnapshot) =
        let waiting = questions state

        waiting
        |> List.tryFind (fun (sid, _, question) -> state.channelQuestion = Some(sid, question.id))
        |> Option.orElseWith (fun () -> List.tryHead waiting)

    let private questionKey (sid, _, (question: QuestionSnapshot)) = sid, question.id

    let private selectQuestion key (state: ClientSnapshot) =
        { state with
            channelQuestion = Some key
            interaction =
                { state.interaction with
                    focusIntent = FocusIntent.PanelOpened PanelKind.Question } }

    let openQuestion sid (state: ClientSnapshot) =
        match questions state |> List.tryFind (fun (session, _, _) -> session = sid) with
        | Some target ->
            let selected = selectQuestion (questionKey target) state

            match selected.panel with
            | Some { state = PanelState.Question _ } -> selected, []
            | _ -> ClientPanels.openPanel (PanelState.Question None) selected, []
        | None -> state, []

    let stepQuestion delta (state: ClientSnapshot) =
        let waiting = questions state

        match state.panel, currentQuestion state with
        | Some { state = PanelState.Question _ }, Some current ->
            let index =
                waiting |> List.findIndex (fun row -> questionKey row = questionKey current)

            let target = waiting[(index + delta + waiting.Length) % waiting.Length]
            selectQuestion (questionKey target) state, []
        | _ -> state, []

    let selectAnswer sid question value (state: ClientSnapshot) =
        if
            currentQuestion state
            |> Option.exists (fun row -> questionKey row = (sid, question))
        then
            { state with
                roomAnswerOptions = state.roomAnswerOptions.Add((state.active.target, sid, question), value) },
            []
        else
            state, []

    let reconcileQuestion (state: ClientSnapshot) =
        match state.activeChannel, state.panel, currentQuestion state with
        | Some _, Some { state = PanelState.Question _ }, Some target ->
            let key = questionKey target

            match state.channelQuestion with
            | Some previous when previous <> key -> selectQuestion key state
            | _ ->
                { state with
                    channelQuestion = Some key }
        | Some _, Some { state = PanelState.Question _ }, None when not (hasQuestions state) ->
            ClientPanels.pop { state with channelQuestion = None }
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
                                        m.session_id = sid && (m.question |> Option.exists (fun q -> q.id = question))
                                    then
                                        { m with question = None }
                                    else
                                        m) } })
            (settleQuestions cid ((=) (sid, question)) state)
