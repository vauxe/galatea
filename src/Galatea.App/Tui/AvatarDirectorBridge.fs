namespace Galatea.Tui

open System
open Galatea.Avatar
open Galatea.Protocol

module internal AvatarDirectorBridge =
    type Boundary =
        { Tail: string option
          Position: int64 option }

    type Tracker =
        { Surface: ActiveSurface option
          Session: string option
          Connected: bool
          DisconnectedSession: SessionSnapshot option
          StaleCalls: Set<string>
          Stepping: bool
          TurnStartedAt: float
          Boundary: Boundary
          HistoryRequest: string option
          TurnBoundary: Boundary
          TurnItems: Set<string>
          ReplayedTurnItems: Set<string>
          ToolIds: Set<string>
          TurnFailed: bool
          HasError: bool
          StreamingLengths: Map<string, int>
          StreamingChunkCount: int
          CompactRequest: string option
          Compacting: bool
          CompactBoundary: Boundary
          CompletedTurnRevision: int
          CompactCompletedRevision: int
          LastTurnDurationSeconds: float
          LastTurnToolCount: int
          ModelActive: bool
          Sending: bool
          LastModelActivityAt: float option }

    let private emptyBoundary = { Tail = None; Position = None }

    let initial =
        { Surface = None
          Session = None
          Connected = false
          DisconnectedSession = None
          StaleCalls = Set.empty
          Stepping = false
          TurnStartedAt = 0.
          Boundary = emptyBoundary
          HistoryRequest = None
          TurnBoundary = emptyBoundary
          TurnItems = Set.empty
          ReplayedTurnItems = Set.empty
          ToolIds = Set.empty
          TurnFailed = false
          HasError = false
          StreamingLengths = Map.empty
          StreamingChunkCount = 0
          CompactRequest = None
          Compacting = false
          CompactBoundary = emptyBoundary
          CompletedTurnRevision = 0
          CompactCompletedRevision = 0
          LastTurnDurationSeconds = 0.
          LastTurnToolCount = 0
          ModelActive = false
          Sending = false
          LastModelActivityAt = None }

    let private boundary (items: ClientItem list) =
        { Tail = items |> List.tryLast |> Option.map _.id
          Position = items |> List.choose _.recordPosition |> List.sortDescending |> List.tryHead }

    let private newerThan baseline (items: ClientItem list) =
        let afterTail =
            items
            |> List.skipWhile (fun item -> Some item.id <> baseline.Tail)
            |> function
                | [] -> []
                | _ :: tail -> tail
            |> List.map _.id
            |> Set.ofList

        fun (item: ClientItem) ->
            match item.recordPosition, baseline.Position with
            | Some position, Some before -> position > before
            | _ -> baseline.Tail.IsNone || afterTail.Contains item.id

    let private interrupted (item: ClientItem) =
        item.state = ItemState.Interrupted
        || (item.kind = ItemKind.Notice
            && (item.text = "Interrupted." || item.text = "Compaction interrupted."))

    let private error (item: ClientItem) =
        item.state = ItemState.Failed
        || item.state = ItemState.Refused
        || item.state = ItemState.Unknown
        || (item.kind = ItemKind.Notice && not (interrupted item))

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

    let observe now clickRevision inactivitySeconds sleepSeconds (snapshot: ClientSnapshot) tracker =
        let tracker =
            if tracker.Surface = Some snapshot.active then
                tracker
            else
                initial

        let session =
            activeSession snapshot
            |> Option.orElseWith (fun () ->
                snapshot.activeChannel
                |> Option.bind (fun channel ->
                    tracker.Session
                    |> Option.filter (fun id ->
                        channel.snapshot.members
                        |> List.exists (fun member_ ->
                            member_.actor_kind = ChannelActorKind.Session && member_.actor_id = id))
                    |> Option.bind snapshot.sessions.TryFind))

        let sessionId = session |> Option.map _.session

        let conversationKey =
            sessionId |> Option.map (fun id -> ClientConversations.keyFor id snapshot)

        let conversation =
            conversationKey
            |> Option.bind snapshot.conversations.TryFind
            |> Option.defaultWith (fun () ->
                if snapshot.activeChannel.IsSome then
                    ClientConversations.fresh snapshot.workdir
                else
                    ClientState.conversation snapshot)

        let identity = sessionId |> Option.orElse (Some snapshot.active.target)
        let sameSession = tracker.Session = identity
        let tracker = if sameSession then tracker else initial

        // Metadata replies replace the stored Session snapshot; only live broadcasts add to liveSessions.
        let refreshed =
            match session, tracker.DisconnectedSession with
            | Some current, Some previous -> not (obj.ReferenceEquals(current, previous))
            | _ -> false

        let connected =
            snapshot.connected
            && (not sameSession
                || tracker.Connected
                || refreshed
                || (sessionId |> Option.forall snapshot.liveSessions.Contains))

        let continuing = connected && tracker.Connected
        let items = ConversationItems.ordered conversation

        let sessionCalls =
            sessionId
            |> Option.map (fun id -> ClientState.activeCalls id snapshot)
            |> Option.defaultValue []

        let staleCalls =
            if snapshot.connected && tracker.StaleCalls.IsEmpty then
                Set.empty
            else
                let retained =
                    [ for call in sessionCalls do
                          if call.state = CallRunState.Running then
                              yield call.call
                      for item in items do
                          if item.state = ItemState.Running || item.state = ItemState.Streaming then
                              yield! Option.toList item.call ]
                    |> Set.ofList

                if snapshot.connected then
                    Set.intersect tracker.StaleCalls retained
                else
                    retained

        let isCurrentCall (item: ClientItem) =
            item.call |> Option.forall (fun id -> not (staleCalls.Contains id))

        let isLiveItem (item: ClientItem) =
            (item.state = ItemState.Running || item.state = ItemState.Streaming)
            && isCurrentCall item

        let stepping = connected && Option.exists _.stepping session
        let starting = stepping && not tracker.Stepping
        let observingTurn = stepping || (continuing && tracker.Stepping)
        let hasQuestion = ClientState.hasQuestions snapshot

        let waiting =
            session |> Option.exists (fun value -> value.state = SessionRunState.Waiting)

        let currentBoundary = boundary items

        let turnBoundary =
            if starting then
                if continuing then tracker.Boundary else currentBoundary
            else
                tracker.TurnBoundary

        let inTurn = newerThan turnBoundary items

        let historyRequest = conversation.historyRequest |> Option.map fst

        let replayedHistory =
            tracker.HistoryRequest.IsSome && tracker.HistoryRequest <> historyRequest

        let replayedTurnItems =
            let previous =
                if observingTurn && not starting then
                    tracker.ReplayedTurnItems
                else
                    Set.empty

            if observingTurn && replayedHistory then
                (previous, items)
                ||> List.fold (fun excluded item ->
                    if inTurn item && not (isLiveItem item) then
                        excluded.Add item.id
                    else
                        excluded)
            else
                previous

        let turnItems =
            if observingTurn then
                let observed =
                    items
                    |> List.filter (fun item ->
                        isLiveItem item || (inTurn item && not (replayedTurnItems.Contains item.id)))
                    |> List.map _.id
                    |> Set.ofList

                Set.union (if starting then Set.empty else tracker.TurnItems) observed
            else
                tracker.TurnItems

        let currentTurnItems = items |> List.filter (fun item -> turnItems.Contains item.id)

        let calls =
            if connected then
                sessionCalls |> List.filter (fun call -> not (staleCalls.Contains call.call))
            else
                []

        let running = calls |> List.filter (fun call -> call.state = CallRunState.Running)

        let toolNames =
            [ for call in running do
                  match call.target with
                  | CallTargetView.Tool name -> yield name
                  | _ -> ()
              for item in items do
                  if connected && item.state = ItemState.Running && isCurrentCall item then
                      yield! Option.toList item.tool ]

        let streaming =
            [ if connected then
                  for item in items do
                      if
                          item.kind = ItemKind.Assistant
                          && item.state = ItemState.Streaming
                          && isCurrentCall item
                      then
                          yield item.id, ClientText.length item.textContent

                  for channel in Option.toList snapshot.activeChannel do
                      for KeyValue(id, stream) in channel.streams do
                          yield "channel:" + id, ClientText.length stream.text ]
            |> Map.ofList

        let chunks =
            streaming
            |> Map.fold
                (fun count id length ->
                    if length > (tracker.StreamingLengths.TryFind id |> Option.defaultValue 0) then
                        count + 1
                    else
                        count)
                0

        let toolIds =
            if observingTurn then
                [ for item in currentTurnItems do
                      if
                          (item.kind = ItemKind.Tool || item.kind = ItemKind.Shell)
                          && isCurrentCall item
                          && (item.state = ItemState.Running
                              || item.state = ItemState.Streaming
                              || (turnBoundary.Tail.IsSome && inTurn item))
                      then
                          yield defaultArg item.call item.id
                  for call in calls do
                      match call.target with
                      | CallTargetView.Tool _ when
                          call.state = CallRunState.Running
                          || (turnBoundary.Position |> Option.exists (fun before -> call.sequence > before))
                          ->
                          yield call.call
                      | _ -> () ]
                |> Set.ofList
                |> Set.union (if starting then Set.empty else tracker.ToolIds)
            else
                tracker.ToolIds

        let compactRequest =
            snapshot.pending
            |> Map.toList
            |> List.tryPick (fun (id, pending) ->
                match pending.request with
                | Request.Control(_, ControlRequest.Compact(target, _)) when Some target = sessionId -> Some id
                | _ -> None)

        let compactStarting =
            connected && compactRequest.IsSome && compactRequest <> tracker.CompactRequest

        let conditionError =
            snapshot.feedback.conditions
            |> Map.exists (fun _ condition ->
                not condition.dismissed
                && (condition.target.IsNone || condition.target = Some snapshot.active.target))

        let outcomes =
            if not continuing then
                []
            elif observingTurn then
                currentTurnItems
            elif tracker.Boundary.Tail.IsSome && not replayedHistory then
                items |> List.filter (newerThan tracker.Boundary items)
            else
                []

        let outcomeError =
            (continuing && not starting && not compactStarting && tracker.HasError)
            || (outcomes |> List.exists error)

        let hasError = not snapshot.connected || conditionError || outcomeError

        let cancelled =
            sessionId |> Option.exists (fun id -> ClientState.hasPendingCancel id snapshot)

        let failed =
            hasError
            || (continuing && not starting && tracker.TurnFailed)
            || (outcomes |> List.exists interrupted)
            || cancelled

        let completed =
            continuing
            && tracker.Stepping
            && not stepping
            && not waiting
            && not hasQuestion
            && not failed
            && (currentTurnItems
                |> List.exists (fun item -> item.kind = ItemKind.Assistant && item.state = ItemState.Complete))

        let compactBoundary =
            if compactStarting then
                currentBoundary
            else
                tracker.CompactBoundary

        let compactItems = items |> List.filter (newerThan compactBoundary items)

        let compactFailed =
            hasError || cancelled || (compactItems |> List.exists interrupted)

        let compacted =
            continuing
            && tracker.Compacting
            && not compactFailed
            && (compactItems
                |> List.exists (fun item -> item.kind = ItemKind.Summary && item.state = ItemState.Complete))

        let compacting =
            not compactFailed
            && not compacted
            && (compactStarting
                || (tracker.Compacting
                    && not (tracker.Stepping && not stepping)
                    && (compactRequest.IsSome || stepping)))

        let turnNow =
            if snapshot.nowMs > 0L then
                float snapshot.nowMs / 1000.
            else
                now

        let started = if starting then turnNow else tracker.TurnStartedAt

        let modelActive =
            connected
            && (stepping
                || not running.IsEmpty
                || not streaming.IsEmpty
                || (items
                    |> List.exists (fun item ->
                        item.kind = ItemKind.Tool
                        && item.state = ItemState.Running
                        && isCurrentCall item)))

        let sending =
            snapshot.pending
            |> Map.exists (fun _ pending ->
                match pending.request with
                | Request.Message message ->
                    not message.context_only
                    && (session
                        |> Option.exists (fun current ->
                            match message.target with
                            | MessageTarget.Session id -> id = current.session || pending.target = current.session
                            | MessageTarget.Selector(selector, _) ->
                                current.parent.IsNone && selector = current.selector))
                | Request.Channel(_, ChannelRequest.Post(channelId, _, _)) ->
                    snapshot.activeChannel
                    |> Option.exists (fun channel -> channel.snapshot.channel_id = channelId)
                | _ -> false)

        let next =
            { Surface = Some snapshot.active
              Session = identity
              Connected = connected
              DisconnectedSession =
                if connected then None
                elif snapshot.connected then tracker.DisconnectedSession
                else session
              StaleCalls = staleCalls
              Stepping = stepping
              TurnStartedAt = started
              Boundary = currentBoundary
              HistoryRequest = historyRequest
              TurnBoundary = turnBoundary
              TurnItems = turnItems
              ReplayedTurnItems = replayedTurnItems
              ToolIds = toolIds
              TurnFailed = failed
              HasError = outcomeError && not completed
              StreamingLengths = streaming
              StreamingChunkCount = tracker.StreamingChunkCount + chunks
              CompactRequest =
                compactRequest
                |> Option.orElse (if sameSession then tracker.CompactRequest else None)
              Compacting = compacting
              CompactBoundary = compactBoundary
              CompletedTurnRevision = tracker.CompletedTurnRevision + (if completed then 1 else 0)
              CompactCompletedRevision = tracker.CompactCompletedRevision + (if compacted then 1 else 0)
              LastTurnDurationSeconds =
                if completed then
                    max 0. (turnNow - started)
                else
                    tracker.LastTurnDurationSeconds
              LastTurnToolCount =
                if completed then
                    toolIds.Count
                else
                    tracker.LastTurnToolCount
              ModelActive = modelActive
              Sending = sending
              LastModelActivityAt =
                if modelActive || completed || compacted then
                    Some now
                elif tracker.Sending && not sending then
                    if hasError || cancelled then
                        tracker.LastModelActivityAt
                    else
                        None
                elif continuing && tracker.ModelActive then
                    Some now
                else
                    tracker.LastModelActivityAt }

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

        let runningTool = conversation.shellRunning.IsSome || not toolNames.IsEmpty

        { NowSeconds = now
          Connected = snapshot.connected
          HasError = hasError
          HasDestructiveConfirm =
            (snapshot.panel |> Option.exists destructivePanel)
            || (session |> Option.bind _.question |> Option.exists QuestionSnapshot.isApproval)
            || (ClientState.channelQuestions snapshot
                |> List.exists (fun (_, _, question) -> QuestionSnapshot.isApproval question))
          HasQuestion = hasQuestion
          HasSetupPrompt =
            ClientState.modelUnconfigured snapshot
            || (snapshot.panel |> Option.exists (fun panel -> panel.name = PanelKind.QuickSetup))
          IsThinking = (stepping || compacting) && streaming.IsEmpty && not runningTool
          IsRunningTool = runningTool
          IsExploringWebOrMcp =
            toolNames
            |> List.exists (fun name ->
                name = "web_fetch"
                || name.StartsWith("mcp_", StringComparison.Ordinal)
                || name.StartsWith("mcp/", StringComparison.Ordinal))
          IsStreaming = not streaming.IsEmpty
          StreamingChunkCount = next.StreamingChunkCount
          IsTypingComposer =
            (ClientState.composerEditor snapshot).Length > 0
            || (snapshot.activeChannel.IsNone
                && not (ClientState.conversation snapshot).attachments.IsEmpty)
            || (snapshot.panel |> Option.exists (fun panel -> panel.name = PanelKind.Reference))
          IsBrowsingPanel = snapshot.panel.IsSome || ClientState.omniPaletteVisible snapshot
          ContextPressure = pressure
          LastTurnDurationSeconds = next.LastTurnDurationSeconds
          LastTurnToolCount = next.LastTurnToolCount
          CompletedTurnRevision = next.CompletedTurnRevision
          CompactCompletedRevision = next.CompactCompletedRevision
          ClickRevision = clickRevision
          InactivitySeconds = inactivitySeconds
          CacheAgeSeconds =
            if modelActive || sending then
                None
            else
                next.LastModelActivityAt |> Option.map (fun last -> now - last)
          CacheWarnSeconds = min 240. (sleepSeconds * 0.8)
          InactivitySleepSeconds = sleepSeconds },
        next

    let step input (previous: Tracker) (current: Tracker) director =
        AvatarDirector.step
            input
            (if previous.Surface <> current.Surface || previous.Session <> current.Session then
                 AvatarDirector.initial
             else
                 director)
