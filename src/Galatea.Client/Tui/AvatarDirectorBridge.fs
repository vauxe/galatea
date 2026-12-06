namespace Galatea.Tui

open System
open Galatea.Avatar
open Galatea.Protocol

module internal AvatarDirectorBridge =
    let private staleCalls =
        function
        | DirectorConnection.Initial -> Set.empty
        | DirectorConnection.Observing calls
        | DirectorConnection.AwaitingRefresh(_, calls) -> calls

    let private connected (snapshot: Galatea.Tui.DirectorInput) =
        snapshot.transportConnected
        && (match snapshot.signals.connection with
            | DirectorConnection.AwaitingRefresh _ -> false
            | _ -> true)

    let private calls (snapshot: Galatea.Tui.DirectorInput) =
        if connected snapshot then
            let stale = staleCalls snapshot.signals.connection
            snapshot.calls |> List.filter (fun call -> not (stale.Contains call.call))
        else
            []

    let private live (snapshot: Galatea.Tui.DirectorInput) (item: ClientItem) =
        connected snapshot
        && (item.state = ItemState.Running || item.state = ItemState.Streaming)
        && (item.call
            |> Option.forall (fun id -> not ((staleCalls snapshot.signals.connection).Contains id)))

    let private streams (snapshot: Galatea.Tui.DirectorInput) (items: ClientItem list) =
        [
            for item in items do
                if
                    item.kind = ItemKind.Assistant
                    && item.state = ItemState.Streaming
                    && live snapshot item
                then
                    yield item.id, ClientText.length item.textContent
            if connected snapshot then
                yield! Map.toList snapshot.groupStreams
        ]
        |> Map.ofList

    let private modelActive
        (snapshot: Galatea.Tui.DirectorInput)
        (session: SessionDetail option)
        (items: ClientItem list)
        =
        connected snapshot
        && ((session |> Option.exists _.stepping)
            || (calls snapshot |> List.exists (fun call -> call.state = CallRunState.Running))
            || not (streams snapshot items).IsEmpty
            || (items
                |> List.exists (fun item ->
                    item.kind = ItemKind.Tool
                    && item.state = ItemState.Running
                    && live snapshot item)))

    let private interrupted (item: ClientItem) =
        item.state = ItemState.Interrupted
        || item.body = ClientItemBody.Notice NoticeDisposition.Interrupted

    let private error (item: ClientItem) =
        item.state = ItemState.Failed
        || item.state = ItemState.Refused
        || item.state = ItemState.Unknown
        || item.body = ClientItemBody.Notice NoticeDisposition.Failure

    let advance nowMs (before: Galatea.Tui.DirectorInput option) (snapshot: Galatea.Tui.DirectorInput) =
        let session = snapshot.session
        let sessionId = session |> Option.map _.session

        let same =
            before
            |> Option.exists (fun prior ->
                prior.surface = snapshot.surface
                && (prior.session |> Option.map _.session) = sessionId)

        let previous = if same then before else None

        let memory = if same then snapshot.signals else DirectorSignals.empty

        let items = snapshot.items.active
        let previousSession = previous |> Option.bind _.session

        let previousItems =
            previous |> Option.map _.items |> Option.defaultValue DirectorItems.empty

        let retainedCalls =
            [
                for call in snapshot.calls do
                    if call.state = CallRunState.Running then
                        yield call.call
                for item in items do
                    if item.state = ItemState.Running || item.state = ItemState.Streaming then
                        yield! Option.toList item.call
            ]
            |> Set.ofList

        let connection =
            if not snapshot.transportConnected then
                DirectorConnection.AwaitingRefresh(session, retainedCalls)
            else
                match memory.connection with
                | DirectorConnection.AwaitingRefresh(old, stale) ->
                    let refreshed =
                        (match old, session with
                         | Some old, Some current -> not (obj.ReferenceEquals(old, current))
                         | _ -> false)
                        || snapshot.sessionRefreshed

                    if refreshed then
                        DirectorConnection.Observing(Set.intersect stale retainedCalls)
                    else
                        DirectorConnection.AwaitingRefresh(old, Set.intersect stale retainedCalls)
                | _ -> DirectorConnection.Observing(Set.intersect (staleCalls memory.connection) retainedCalls)

        let observed =
            { snapshot with
                signals =
                    { memory with
                        connection = connection
                        session = sessionId
                    }
            }

        let current = connected observed
        let continuing = previous |> Option.exists connected
        let stepping = current && (session |> Option.exists _.stepping)
        let wasStepping = continuing && (previousSession |> Option.exists _.stepping)
        let starting = stepping && not wasStepping

        let historyReply =
            previous
            |> Option.exists (fun prior ->
                prior.historyRequest.IsSome && prior.historyRequest <> snapshot.historyRequest)

        let priorById = previousItems.entries
        let priorPosition = previousItems.position

        let candidates =
            if
                obj.ReferenceEquals(priorById, snapshot.items.entries)
                || not continuing
                || historyReply
            then
                Seq.ofList items
            else
                match snapshot.items.edited with
                | Some(before, changes) when obj.ReferenceEquals(before, priorById) -> Seq.append changes items
                | _ -> Map.values snapshot.items.entries

        let changed =
            candidates
            |> Seq.filter (fun item ->
                if live observed item then
                    true
                elif
                    not continuing
                    || historyReply
                    || (priorById.IsEmpty && not stepping && not wasStepping && memory.compaction.IsNone)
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
            |> List.ofSeq

        let request = snapshot.compactRequest

        let compactStarting =
            current
            && request.IsSome
            && (memory.compaction |> Option.map _.requestId) <> request

        let cancelled = snapshot.cancelled

        let outcomeError =
            (continuing && not starting && not compactStarting && memory.hasError)
            || (changed |> List.exists error)

        let hasError =
            not snapshot.transportConnected || snapshot.conditionError || outcomeError

        let failed = hasError || cancelled || (changed |> List.exists interrupted)

        let turn =
            if stepping || wasStepping then
                let prior =
                    if starting then
                        {
                            startedMs =
                                if snapshot.transitionMs > 0L then
                                    snapshot.transitionMs
                                else
                                    nowMs
                            tools = Set.empty
                            failed = false
                            answered = false
                            boundaryKnown = not (if continuing then priorById else snapshot.items.entries).IsEmpty
                        }
                    else
                        memory.turn
                        |> Option.defaultValue
                            {
                                startedMs = nowMs
                                tools = Set.empty
                                failed = false
                                answered = false
                                boundaryKnown = not priorById.IsEmpty
                            }

                let tools =
                    [
                        for item in changed do
                            if
                                (item.kind = ItemKind.Tool || item.kind = ItemKind.Shell)
                                && (live observed item || prior.boundaryKnown)
                            then
                                yield defaultArg item.call item.id
                        for call in calls observed do
                            if
                                not call.target.isModel
                                && (call.state = CallRunState.Running
                                    || (priorPosition |> Option.exists (fun position -> call.sequence > position)))
                            then
                                yield call.call
                    ]
                    |> Set.ofList

                Some
                    { prior with
                        tools = Set.union prior.tools tools
                        failed = prior.failed || failed
                        answered =
                            prior.answered
                            || (changed
                                |> List.exists (fun item ->
                                    item.kind = ItemKind.Assistant && item.state = ItemState.Complete))
                    }
            else
                memory.turn

        let completedTurn =
            turn
            |> Option.filter (fun turn ->
                continuing
                && wasStepping
                && not stepping
                && not snapshot.hasQuestion
                && not (session |> Option.exists (fun value -> value.state = SessionRunState.Waiting))
                && turn.answered
                && not turn.failed)

        let completed = completedTurn.IsSome

        let compact =
            if compactStarting then
                request
                |> Option.map (fun request ->
                    {
                        requestId = request
                        afterPosition = snapshot.items.position
                    })
            else
                memory.compaction

        let compacted =
            continuing
            && not failed
            && (compact
                |> Option.exists (fun compact ->
                    changed
                    |> List.exists (fun item ->
                        item.kind = ItemKind.Summary
                        && item.state = ItemState.Complete
                        && (match item.recordPosition, compact.afterPosition with
                            | Some now, Some before -> now > before
                            | _ -> true))))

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
            |> Option.map (fun prior -> streams prior previousItems.active)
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
            |> Option.exists (fun prior -> modelActive prior previousSession previousItems.active)

        let isSending = snapshot.sending
        let wasSending = previous |> Option.exists _.sending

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

        {
            session = sessionId
            connection = connection
            items = { snapshot.items with edited = None }
            turn = turn
            compaction = compact
            hasError = outcomeError && not completed
            streamingChunks = memory.streamingChunks + chunks
            completedTurns = memory.completedTurns + (if completed then 1 else 0)
            completedCompactions = memory.completedCompactions + (if compacted then 1 else 0)
            lastTurnDurationSeconds =
                match completedTurn with
                | Some turn ->
                    float (
                        (if snapshot.transitionMs > 0L then
                             snapshot.transitionMs
                         else
                             nowMs)
                        - turn.startedMs
                    )
                    / 1000.
                    |> max 0.
                | None -> memory.lastTurnDurationSeconds
            lastTurnToolCount =
                match completedTurn with
                | Some turn -> turn.tools.Count
                | None -> memory.lastTurnToolCount
            lastModelActivityMs = lastActivity
        }

    let observe nowMs now clickRevision inactivitySeconds sleepSeconds (snapshot: Galatea.Tui.DirectorInput) =
        let session = snapshot.session
        let items = snapshot.items.active
        let streaming = streams snapshot items

        let tools =
            [
                for call in calls snapshot do
                    match call.target with
                    | CallTargetView.Tool identity when call.state = CallRunState.Running -> yield identity
                    | _ -> ()
                for item in items do
                    if item.kind = ItemKind.Tool && live snapshot item then
                        yield! Option.toList item.toolIdentity
            ]

        let runningTool = snapshot.shellRunning || not tools.IsEmpty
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

        {
            NowSeconds = now
            Connected = snapshot.transportConnected
            HasError =
                not snapshot.transportConnected
                || snapshot.conditionError
                || snapshot.signals.hasError
            HasDestructiveConfirm = snapshot.hasDestructiveConfirm
            HasQuestion = snapshot.hasQuestion
            HasSetupPrompt = snapshot.hasSetupPrompt
            SetupCue =
                match snapshot.setupReaction with
                | Some SetupWizard.Reaction.Waiting -> Some SetupCue.Waiting
                | Some SetupWizard.Reaction.Error -> Some SetupCue.Error
                | Some SetupWizard.Reaction.Idle -> None
                | None ->
                    snapshot.setupCompletedAt
                    |> Option.map (fun completed -> 2.5 - float (max 0L (nowMs - completed)) / 1000.)
                    |> Option.filter (fun remaining -> remaining > 0.)
                    |> Option.map SetupCue.Completed
            IsThinking =
                ((connected snapshot && (session |> Option.exists _.stepping))
                 || snapshot.signals.compaction.IsSome)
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
            StreamingChunkCount = snapshot.signals.streamingChunks
            IsTypingComposer = snapshot.typingComposer
            IsBrowsingPanel = snapshot.browsing
            ContextPressure = pressure
            LastTurnDurationSeconds = snapshot.signals.lastTurnDurationSeconds
            LastTurnToolCount = snapshot.signals.lastTurnToolCount
            CompletedTurnRevision = snapshot.signals.completedTurns
            CompactCompletedRevision = snapshot.signals.completedCompactions
            ClickRevision = clickRevision
            InactivitySeconds = inactivitySeconds
            CacheAgeSeconds =
                if active || snapshot.sending then
                    None
                else
                    snapshot.signals.lastModelActivityMs
                    |> Option.map (fun last -> float (nowMs - last) / 1000.)
            CacheWarnSeconds = min 240. (sleepSeconds * 0.8)
            InactivitySleepSeconds = sleepSeconds
        }

/// One publication gives both renderers the same animation time and director output.
type internal StagePerformance =
    {
        Timeline: AnimationTime
        Now: float
        Output: DirectorOutput
        IdentityChanged: bool
        AgentActive: bool
        SleepAt: float
        ParkedSeconds: float
        WakeAt: float
        WakeFrom: float32
        Wakeup: float option
        LipSilent: bool
    }

type internal AvatarDirectorRunner(sleepSeconds, ?getTimestamp: unit -> int64) =
    let getTimestamp = defaultArg getTimestamp System.Diagnostics.Stopwatch.GetTimestamp
    let clock = AnimationClock(getTimestamp = getTimestamp)
    let mutable identity = None
    let mutable director = AvatarDirector.initial
    let mutable lastActive = clock.Snapshot.Anchor
    let mutable activeUi = false
    let mutable clickRevision = 0
    let mutable sleepAt = Double.PositiveInfinity
    let mutable wakeAt = 0.
    let mutable wakeFrom = 0.f
    let mutable parkedSeconds = 0.

    member _.NotifyUserActivity() = lastActive <- getTimestamp ()

    member this.Poke() =
        clickRevision <- clickRevision + 1
        this.NotifyUserActivity()

    member _.Publish(snapshot: Galatea.Tui.DirectorInput) =
        let timestamp = getTimestamp ()
        let timeline = clock.Snapshot
        let now = timeline.At timestamp
        let nextIdentity = snapshot.surface, snapshot.signals.session
        let changed = identity <> Some nextIdentity

        if changed then
            director <- AvatarDirector.initial
            clickRevision <- 0

        if identity.IsNone then
            lastActive <- timestamp

        let observation =
            AvatarDirectorBridge.observe
                Environment.TickCount64
                now
                clickRevision
                (now - timeline.At lastActive)
                sleepSeconds
                snapshot

        let active = AvatarDirector.isActive observation

        if active || activeUi then
            lastActive <- timestamp

        activeUi <- active

        let input =
            { observation with
                InactivitySeconds = now - timeline.At lastActive
            }

        let output, next = AvatarDirector.step input director
        identity <- Some nextIdentity
        director <- next

        let deadline =
            if active then
                Double.PositiveInfinity
            else
                timeline.At lastActive + sleepSeconds

        if now >= sleepAt && (active || deadline > now) then
            let previous =
                { Scene.initial with
                    PresenceStart = wakeAt
                    PresenceFrom = wakeFrom
                }

            let frozen =
                AvatarPresence.atTime (now - parkedSeconds) (sleepAt - parkedSeconds) previous

            wakeFrom <- AvatarPresence.sleepWeight frozen
            parkedSeconds <- now - frozen.Time
            wakeAt <- frozen.Time

        sleepAt <- deadline

        {
            Timeline = timeline
            Now = now
            Output = output
            IdentityChanged = changed
            AgentActive = input.IsThinking || input.IsRunningTool || input.IsStreaming
            SleepAt = deadline - parkedSeconds
            ParkedSeconds = parkedSeconds
            WakeAt = wakeAt
            WakeFrom = wakeFrom
            Wakeup = AvatarDirector.nextWakeup input next
            LipSilent = AvatarDirector.isLipSilent now next
        }
