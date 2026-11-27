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
          Stepping: bool
          TurnStartedAt: float
          Boundary: Boundary
          TurnBoundary: Boundary
          TurnItems: Set<string>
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
          LastTurnToolCount: int }

    let private emptyBoundary = { Tail = None; Position = None }

    let initial =
        { Surface = None
          Session = None
          Stepping = false
          TurnStartedAt = 0.
          Boundary = emptyBoundary
          TurnBoundary = emptyBoundary
          TurnItems = Set.empty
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
          LastTurnToolCount = 0 }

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

        let conversation =
            sessionId
            |> Option.bind (fun id -> snapshot.conversations.TryFind(ClientConversations.keyFor id snapshot))
            |> Option.defaultWith (fun () ->
                if snapshot.activeChannel.IsSome then
                    ClientConversations.fresh snapshot.workdir
                else
                    ClientState.conversation snapshot)

        let identity = sessionId |> Option.orElse (Some snapshot.active.target)
        let sameSession = tracker.Session = identity
        let tracker = if sameSession then tracker else initial
        let items = ConversationItems.ordered conversation
        let stepping = session |> Option.exists _.stepping
        let starting = stepping && not tracker.Stepping
        let observingTurn = starting || tracker.Stepping
        let hasQuestion = ClientState.hasQuestions snapshot

        let waiting =
            session |> Option.exists (fun value -> value.state = SessionRunState.Waiting)

        let currentBoundary = boundary items

        let turnBoundary =
            if starting then
                if sameSession then tracker.Boundary else currentBoundary
            else
                tracker.TurnBoundary

        let inTurn = newerThan turnBoundary items

        let turnItems =
            if observingTurn then
                let observed =
                    items
                    |> List.filter (fun item ->
                        inTurn item
                        || item.state = ItemState.Running
                        || item.state = ItemState.Streaming)
                    |> List.map _.id
                    |> Set.ofList

                Set.union (if starting then Set.empty else tracker.TurnItems) observed
            else
                tracker.TurnItems

        let currentTurnItems = items |> List.filter (fun item -> turnItems.Contains item.id)

        let calls =
            sessionId
            |> Option.map (fun id -> ClientState.activeCalls id snapshot)
            |> Option.defaultValue []

        let running = calls |> List.filter (fun call -> call.state = CallRunState.Running)

        let toolNames =
            [ for call in running do
                  match call.target with
                  | CallTargetView.Tool name -> yield name
                  | _ -> ()
              for item in items do
                  if item.state = ItemState.Running then
                      yield! Option.toList item.tool ]

        let streaming =
            [ for item in items do
                  if item.kind = ItemKind.Assistant && item.state = ItemState.Streaming then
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
            compactRequest.IsSome && compactRequest <> tracker.CompactRequest

        let conditionError =
            snapshot.feedback.conditions
            |> Map.exists (fun _ condition ->
                not condition.dismissed
                && (condition.target.IsNone || condition.target = Some snapshot.active.target))

        let outcomes =
            if observingTurn then
                currentTurnItems
            elif not sameSession then
                items |> List.rev |> List.takeWhile (fun item -> item.kind <> ItemKind.User)
            else
                items |> List.filter (newerThan tracker.Boundary items)

        let hasError =
            not snapshot.connected
            || conditionError
            || (not starting && not compactStarting && tracker.HasError)
            || (outcomes |> List.exists error)

        let cancelled =
            sessionId |> Option.exists (fun id -> ClientState.hasPendingCancel id snapshot)

        let failed =
            hasError
            || (not starting && tracker.TurnFailed)
            || (outcomes |> List.exists interrupted)
            || cancelled

        let completed =
            sameSession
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
            tracker.Compacting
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

        let next =
            { Surface = Some snapshot.active
              Session = identity
              Stepping = stepping
              TurnStartedAt = started
              Boundary = currentBoundary
              TurnBoundary = turnBoundary
              TurnItems = turnItems
              ToolIds = toolIds
              TurnFailed = failed
              HasError = hasError && not completed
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
                    tracker.LastTurnToolCount }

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
          WindowFocused = snapshot.windowFocused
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
          IsThinking = stepping && streaming.IsEmpty && not runningTool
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
            || (snapshot.panel |> Option.exists (fun panel -> panel.name = PanelKind.Reference))
          IsBrowsingPanel = snapshot.panel.IsSome || ClientState.omniPaletteVisible snapshot
          ContextPressure = pressure
          LastTurnDurationSeconds = next.LastTurnDurationSeconds
          LastTurnToolCount = next.LastTurnToolCount
          CompletedTurnRevision = next.CompletedTurnRevision
          CompactCompletedRevision = next.CompactCompletedRevision
          ClickRevision = clickRevision
          InactivitySeconds = inactivitySeconds
          InactivitySleepSeconds = sleepSeconds },
        next

    let step input (previous: Tracker) (current: Tracker) director =
        AvatarDirector.step
            input
            (if previous.Surface <> current.Surface || previous.Session <> current.Session then
                 AvatarDirector.initial
             else
                 director)
