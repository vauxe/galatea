namespace Galatea.Tui

open System
open Galatea.Avatar
open Galatea.Protocol

module internal AvatarDirectorBridge =
    let private activeSession (snapshot: ClientSnapshot) =
        match snapshot.activeChannel with
        | Some channel ->
            channel.snapshot.members
            |> List.filter (fun member_ -> member_.actor_kind = ChannelActorKind.Session)
            |> List.sortBy (fun member_ ->
                if channel.streams.ContainsKey member_.actor_id then
                    0
                elif member_.state = Some SessionRunState.Running then
                    1
                elif member_.question.IsSome || member_.state = Some SessionRunState.Waiting then
                    2
                else
                    3)
            |> List.tryPick (fun member_ ->
                if
                    channel.streams.ContainsKey member_.actor_id
                    || member_.state = Some SessionRunState.Running
                    || member_.state = Some SessionRunState.Waiting
                    || member_.question.IsSome
                then
                    snapshot.sessions.TryFind member_.actor_id
                else
                    None)
        | None -> ClientState.selectedSession snapshot

    let activeCharacterHint snapshot =
        let conversation = ClientState.conversation snapshot

        match snapshot.activeChannel, activeSession snapshot with
        | Some _, Some session ->
            Some session.binding.model, session.binding.provider |> Option.orElse conversation.provider
        | _ -> conversation.model, conversation.provider

    let private destructivePanel (panel: ClientPanel) =
        match panel.state with
        | PanelState.Close
        | PanelState.Leave
        | PanelState.Sessions { deletion = Some _ }
        | PanelState.ProfileDetail(ProfileDetail.ConfirmDelete _)
        | PanelState.ChannelDetail(ChannelDetail.ConfirmDelete _) -> true
        | _ -> false

    let private sessionFor (snapshot: ClientSnapshot) =
        activeSession snapshot
        |> Option.orElseWith (fun () ->
            snapshot.activeChannel
            |> Option.bind (fun channel ->
                snapshot.director.session
                |> Option.filter (fun id ->
                    channel.snapshot.members
                    |> List.exists (fun member_ ->
                        member_.actor_kind = ChannelActorKind.Session && member_.actor_id = id))
                |> Option.bind snapshot.sessions.TryFind))

    let private conversationFor session (snapshot: ClientSnapshot) =
        session
        |> Option.map (fun id -> ClientConversations.keyFor id snapshot)
        |> Option.bind snapshot.conversations.TryFind
        |> Option.defaultWith (fun () ->
            if snapshot.activeChannel.IsSome then
                ClientConversations.fresh snapshot.workdir
            else
                ClientState.conversation snapshot)

    let private staleCalls =
        function
        | DirectorConnection.Initial -> Set.empty
        | DirectorConnection.Observing calls
        | DirectorConnection.AwaitingRefresh(_, calls) -> calls

    let private connected (snapshot: ClientSnapshot) =
        snapshot.connected
        && (match snapshot.director.connection with
            | DirectorConnection.AwaitingRefresh _ -> false
            | _ -> true)

    let private calls session (snapshot: ClientSnapshot) =
        if connected snapshot then
            session
            |> Option.map (fun id -> ClientState.activeCalls id snapshot)
            |> Option.defaultValue []
            |> List.filter (fun call -> not ((staleCalls snapshot.director.connection).Contains call.call))
        else
            []

    let private live (snapshot: ClientSnapshot) (item: ClientItem) =
        connected snapshot
        && (item.state = ItemState.Running || item.state = ItemState.Streaming)
        && (item.call
            |> Option.forall (fun id -> not ((staleCalls snapshot.director.connection).Contains id)))

    let private streams (snapshot: ClientSnapshot) (items: ClientItem list) =
        [ for item in items do
              if
                  item.kind = ItemKind.Assistant
                  && item.state = ItemState.Streaming
                  && live snapshot item
              then
                  yield item.id, ClientText.length item.textContent
          if connected snapshot then
              for channel in Option.toList snapshot.activeChannel do
                  for KeyValue(id, stream) in channel.streams do
                      yield "channel:" + id, ClientText.length stream.text ]
        |> Map.ofList

    let private modelActive (snapshot: ClientSnapshot) (session: SessionSnapshot option) (items: ClientItem list) =
        connected snapshot
        && ((session |> Option.exists _.stepping)
            || (calls (session |> Option.map _.session) snapshot
                |> List.exists (fun call -> call.state = CallRunState.Running))
            || not (streams snapshot items).IsEmpty
            || (items
                |> List.exists (fun item ->
                    item.kind = ItemKind.Tool
                    && item.state = ItemState.Running
                    && live snapshot item)))

    let private sending (session: SessionSnapshot option) (snapshot: ClientSnapshot) =
        snapshot.pending
        |> Map.exists (fun _ pending ->
            match pending.request with
            | Request.Message message ->
                not message.context_only
                && (session
                    |> Option.exists (fun current ->
                        match message.target with
                        | MessageTarget.Session id -> id = current.session || pending.target = current.session
                        | MessageTarget.Selector(selector, _) -> current.parent.IsNone && selector = current.selector))
            | Request.Channel(_, ChannelRequest.Post(cid, _, _)) ->
                snapshot.activeChannel
                |> Option.exists (fun channel -> channel.snapshot.channel_id = cid)
            | _ -> false)

    let private interrupted (item: ClientItem) =
        item.state = ItemState.Interrupted
        || item.body = ClientItemBody.Notice NoticeDisposition.Interrupted

    let private error (item: ClientItem) =
        item.state = ItemState.Failed
        || item.state = ItemState.Refused
        || item.state = ItemState.Unknown
        || item.body = ClientItemBody.Notice NoticeDisposition.Failure

    let private position items =
        items
        |> List.choose (fun (item: ClientItem) -> item.recordPosition)
        |> List.sortDescending
        |> List.tryHead

    let private compactRequest session (snapshot: ClientSnapshot) =
        snapshot.pending
        |> Map.toList
        |> List.tryPick (fun (id, pending) ->
            match pending.request with
            | Request.Control(_, ControlRequest.Compact(target, _)) when Some target = session -> Some id
            | _ -> None)

    let advance nowMs (before: ClientSnapshot option) (snapshot: ClientSnapshot) =
        let session = sessionFor snapshot
        let sessionId = session |> Option.map _.session

        let same =
            before
            |> Option.exists (fun prior ->
                prior.active = snapshot.active
                && (sessionFor prior |> Option.map _.session) = sessionId)

        let previous = if same then before else None

        let memory =
            previous |> Option.map _.director |> Option.defaultValue DirectorSignals.empty

        let conversation = conversationFor sessionId snapshot
        let items = ConversationItems.ordered conversation
        let previousSession = previous |> Option.bind sessionFor
        let previousConversation = previous |> Option.map (conversationFor sessionId)

        let previousItems =
            previousConversation
            |> Option.map ConversationItems.ordered
            |> Option.defaultValue []

        let allCalls =
            sessionId
            |> Option.map (fun id -> ClientState.activeCalls id snapshot)
            |> Option.defaultValue []

        let retainedCalls =
            [ for call in allCalls do
                  if call.state = CallRunState.Running then
                      yield call.call
              for item in items do
                  if item.state = ItemState.Running || item.state = ItemState.Streaming then
                      yield! Option.toList item.call ]
            |> Set.ofList

        let connection =
            if not snapshot.connected then
                DirectorConnection.AwaitingRefresh(session, retainedCalls)
            else
                match memory.connection with
                | DirectorConnection.AwaitingRefresh(old, stale) ->
                    let refreshed =
                        (match old, session with
                         | Some old, Some current -> not (obj.ReferenceEquals(old, current))
                         | _ -> false)
                        || (sessionId |> Option.exists snapshot.liveSessions.Contains)

                    if refreshed then
                        DirectorConnection.Observing(Set.intersect stale retainedCalls)
                    else
                        DirectorConnection.AwaitingRefresh(old, Set.intersect stale retainedCalls)
                | _ -> DirectorConnection.Observing(Set.intersect (staleCalls memory.connection) retainedCalls)

        let observed =
            { snapshot with
                director =
                    { memory with
                        connection = connection
                        session = sessionId } }

        let current = connected observed
        let continuing = previous |> Option.exists connected
        let stepping = current && (session |> Option.exists _.stepping)
        let wasStepping = continuing && (previousSession |> Option.exists _.stepping)
        let starting = stepping && not wasStepping

        let historyReply =
            previousConversation
            |> Option.exists (fun prior ->
                prior.historyRequest.IsSome
                && prior.historyRequest <> conversation.historyRequest)

        let priorById = previousItems |> List.map (fun item -> item.id, item) |> Map.ofList
        let priorPosition = position previousItems

        let changed =
            items
            |> List.filter (fun item ->
                if live observed item then
                    true
                elif
                    not continuing
                    || historyReply
                    || (previousItems.IsEmpty
                        && not stepping
                        && not wasStepping
                        && memory.compaction.IsNone)
                then
                    false
                else
                    let newer =
                        match item.recordPosition, priorPosition with
                        | Some now, Some prior -> now > prior
                        | _ -> not (priorById.ContainsKey item.id)

                    newer
                    || (priorById.TryFind item.id
                        |> Option.exists (fun prior -> prior.state <> item.state)))

        let request = compactRequest sessionId snapshot

        let compactStarting =
            current
            && request.IsSome
            && (memory.compaction |> Option.map _.requestId) <> request

        let cancelled =
            sessionId |> Option.exists (fun id -> ClientState.hasPendingCancel id snapshot)

        let conditionError =
            snapshot.feedback.conditions
            |> Map.exists (fun _ condition ->
                not condition.dismissed
                && (condition.target.IsNone || condition.target = Some snapshot.active.target))

        let outcomeError =
            (continuing && not starting && not compactStarting && memory.hasError)
            || (changed |> List.exists error)

        let hasError = not snapshot.connected || conditionError || outcomeError
        let failed = hasError || cancelled || (changed |> List.exists interrupted)

        let turn =
            if stepping || wasStepping then
                let prior =
                    if starting then
                        { startedMs = if snapshot.nowMs > 0L then snapshot.nowMs else nowMs
                          tools = Set.empty
                          failed = false
                          answered = false
                          boundaryKnown = not (if continuing then previousItems else items).IsEmpty }
                    else
                        memory.turn
                        |> Option.defaultValue
                            { startedMs = nowMs
                              tools = Set.empty
                              failed = false
                              answered = false
                              boundaryKnown = not previousItems.IsEmpty }

                let tools =
                    [ for item in changed do
                          if
                              (item.kind = ItemKind.Tool || item.kind = ItemKind.Shell)
                              && (live observed item || prior.boundaryKnown)
                          then
                              yield defaultArg item.call item.id
                      for call in calls sessionId observed do
                          if
                              not call.target.isModel
                              && (call.state = CallRunState.Running
                                  || (priorPosition |> Option.exists (fun position -> call.sequence > position)))
                          then
                              yield call.call ]
                    |> Set.ofList

                Some
                    { prior with
                        tools = Set.union prior.tools tools
                        failed = prior.failed || failed
                        answered =
                            prior.answered
                            || (changed
                                |> List.exists (fun item ->
                                    item.kind = ItemKind.Assistant && item.state = ItemState.Complete)) }
            else
                memory.turn

        let completed =
            continuing
            && wasStepping
            && not stepping
            && not (ClientState.hasQuestions snapshot)
            && not (session |> Option.exists (fun value -> value.state = SessionRunState.Waiting))
            && (turn |> Option.exists (fun turn -> turn.answered && not turn.failed))

        let compact =
            if compactStarting then
                request
                |> Option.map (fun request ->
                    { requestId = request
                      afterPosition = position items })
            else
                memory.compaction

        let compacted =
            continuing
            && compact.IsSome
            && not failed
            && (changed
                |> List.exists (fun item ->
                    item.kind = ItemKind.Summary
                    && item.state = ItemState.Complete
                    && (match item.recordPosition, compact.Value.afterPosition with
                        | Some now, Some before -> now > before
                        | _ -> true)))

        let compact =
            if
                failed
                || compacted
                || (wasStepping && not stepping)
                || (not compactStarting && request.IsNone && not stepping)
            then
                None
            else
                compact

        let streaming = streams observed items

        let previousStreams =
            previous
            |> Option.map (fun prior -> streams prior previousItems)
            |> Option.defaultValue Map.empty

        let chunks =
            streaming
            |> Map.fold
                (fun count id length ->
                    if length > (previousStreams.TryFind id |> Option.defaultValue 0) then
                        count + 1
                    else
                        count)
                0

        let active = modelActive observed session items

        let previousActive =
            previous
            |> Option.exists (fun prior -> modelActive prior previousSession previousItems)

        let isSending = sending session snapshot
        let wasSending = previous |> Option.exists (sending previousSession)

        let lastActivity =
            if active || completed || compacted then
                Some nowMs
            elif wasSending && not isSending then
                if hasError || cancelled then
                    memory.lastModelActivityMs
                else
                    None
            elif current && continuing && previousActive then
                Some nowMs
            else
                memory.lastModelActivityMs

        { snapshot with
            director =
                { session = sessionId
                  connection = connection
                  turn = turn
                  compaction = compact
                  hasError = outcomeError && not completed
                  streamingChunks = memory.streamingChunks + chunks
                  completedTurns = memory.completedTurns + (if completed then 1 else 0)
                  completedCompactions = memory.completedCompactions + (if compacted then 1 else 0)
                  lastTurnDurationSeconds =
                    if completed then
                        float ((if snapshot.nowMs > 0L then snapshot.nowMs else nowMs) - turn.Value.startedMs)
                        / 1000.
                        |> max 0.
                    else
                        memory.lastTurnDurationSeconds
                  lastTurnToolCount =
                    if completed then
                        turn.Value.tools.Count
                    else
                        memory.lastTurnToolCount
                  lastModelActivityMs = lastActivity } }

    let observe nowMs now clickRevision inactivitySeconds sleepSeconds (snapshot: ClientSnapshot) =
        let session = sessionFor snapshot
        let conversation = conversationFor (session |> Option.map _.session) snapshot
        let items = ConversationItems.ordered conversation
        let streaming = streams snapshot items

        let tools =
            [ for call in calls (session |> Option.map _.session) snapshot do
                  match call.target with
                  | CallTargetView.Tool identity when call.state = CallRunState.Running -> yield identity
                  | _ -> ()
              for item in items do
                  if item.kind = ItemKind.Tool && live snapshot item then
                      yield! Option.toList item.toolIdentity ]

        let runningTool = conversation.shellRunning.IsSome || not tools.IsEmpty
        let active = modelActive snapshot session items

        let pressure =
            session
            |> Option.bind (fun value ->
                value.context.estimated_tokens
                |> Option.map (fun used ->
                    if value.context.window_tokens > 0L then
                        Math.Clamp(float32 used / float32 value.context.window_tokens, 0.f, 1.f)
                    else
                        0.f))
            |> Option.defaultValue 0.f

        let conditionError =
            snapshot.feedback.conditions
            |> Map.exists (fun _ condition ->
                not condition.dismissed
                && (condition.target.IsNone || condition.target = Some snapshot.active.target))

        { NowSeconds = now
          Connected = snapshot.connected
          HasError = not snapshot.connected || conditionError || snapshot.director.hasError
          HasDestructiveConfirm =
            (snapshot.panel |> Option.exists destructivePanel)
            || (session |> Option.bind _.question |> Option.exists QuestionSnapshot.isApproval)
            || (ClientState.channelQuestions snapshot
                |> List.exists (fun (_, _, question) -> QuestionSnapshot.isApproval question))
          HasQuestion = ClientState.hasQuestions snapshot
          HasSetupPrompt =
            ClientState.modelUnconfigured snapshot
            || (snapshot.panel |> Option.exists (fun panel -> panel.name = PanelKind.QuickSetup))
          IsThinking =
            ((connected snapshot && (session |> Option.exists _.stepping))
             || snapshot.director.compaction.IsSome)
            && streaming.IsEmpty
            && not runningTool
          IsRunningTool = runningTool
          IsExploringWebOrMcp =
            tools
            |> List.exists (function
                | ToolIdentity.FetchWeb
                | ToolIdentity.Mcp _ -> true
                | _ -> false)
          IsStreaming = not streaming.IsEmpty
          StreamingChunkCount = snapshot.director.streamingChunks
          IsTypingComposer =
            (ClientState.composerEditor snapshot).Length > 0
            || (snapshot.activeChannel.IsNone && not conversation.attachments.IsEmpty)
            || (snapshot.panel |> Option.exists (fun panel -> panel.name = PanelKind.Reference))
          IsBrowsingPanel = snapshot.panel.IsSome || ClientState.omniPaletteVisible snapshot
          ContextPressure = pressure
          LastTurnDurationSeconds = snapshot.director.lastTurnDurationSeconds
          LastTurnToolCount = snapshot.director.lastTurnToolCount
          CompletedTurnRevision = snapshot.director.completedTurns
          CompactCompletedRevision = snapshot.director.completedCompactions
          ClickRevision = clickRevision
          InactivitySeconds = inactivitySeconds
          CacheAgeSeconds =
            if active || sending session snapshot then
                None
            else
                snapshot.director.lastModelActivityMs
                |> Option.map (fun last -> float (nowMs - last) / 1000.)
          CacheWarnSeconds = min 240. (sleepSeconds * 0.8)
          InactivitySleepSeconds = sleepSeconds }

/// Owns animation time and user activity; semantic signals arrive in the client snapshot.
type internal AvatarDirectorRunner(sleepSeconds, ?getTimestamp: unit -> int64) =
    let getTimestamp = defaultArg getTimestamp System.Diagnostics.Stopwatch.GetTimestamp
    let clock = AnimationClock(getTimestamp = getTimestamp)
    let mutable identity = None
    let mutable director = AvatarDirector.initial
    let mutable lastActive = clock.Snapshot.Anchor
    let mutable activeUi = false
    let mutable clickRevision = 0

    member _.Clock = clock
    member _.IsActive = activeUi
    member _.LastActiveTimestamp = lastActive
    member _.NotifyUserActivity(timestamp) = lastActive <- timestamp
    member _.NotifyUserActivity() = lastActive <- getTimestamp ()

    member _.Poke() =
        clickRevision <- clickRevision + 1
        lastActive <- getTimestamp ()

    member _.NextWakeup(input) =
        AvatarDirector.nextWakeup input director

    member _.IsLipSilent(now) = AvatarDirector.isLipSilent now director

    member _.Publish(timestamp, snapshot: ClientSnapshot, onActivity) =
        let now = clock.Snapshot.At timestamp
        let nextIdentity = snapshot.active, snapshot.director.session
        let changed = identity <> Some nextIdentity

        if identity.IsNone then
            lastActive <- timestamp

        if changed then
            director <- AvatarDirector.initial
            clickRevision <- 0

        let observation =
            AvatarDirectorBridge.observe
                Environment.TickCount64
                now
                clickRevision
                (now - clock.Snapshot.At lastActive)
                sleepSeconds
                snapshot

        let active = AvatarDirector.isActive observation

        if active || activeUi then
            onActivity timestamp
            lastActive <- timestamp

        activeUi <- active

        let input =
            { observation with
                InactivitySeconds = now - clock.Snapshot.At lastActive }

        let output, next = AvatarDirector.step input director
        identity <- Some nextIdentity
        director <- next
        struct (input, output, changed)
