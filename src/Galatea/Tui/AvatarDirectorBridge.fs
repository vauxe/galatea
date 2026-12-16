namespace Galatea.Tui

open System
open Galatea.Avatar
open Galatea.Core
open Galatea.Engine

module internal AvatarDirectorBridge =
    let private status value (input: DirectorInput) =
        { input with
            IsThinking = value = SessionStatus.Working
            HasQuestion = value = SessionStatus.NeedsApproval
            IsRunningTool = input.IsRunningTool && value = SessionStatus.Working
            IsStreaming = input.IsStreaming && value = SessionStatus.Working
        }

    let advance (input: DirectorInput) (event: ServerEvent) =
        match event with
        | ServerEvent.Snapshot s ->
            status
                s.status
                { input with
                    Connected = true
                    HasError = false
                    IsStreaming = false
                    IsRunningTool = false
                }
            |> fun input ->
                { input with
                    HasQuestion = input.HasQuestion || not s.pendingQuestions.IsEmpty
                }
        | ServerEvent.StatusChanged s -> status s input
        | ServerEvent.Delta _ ->
            { input with
                IsStreaming = true
                StreamingChunkCount = input.StreamingChunkCount + 1
            }
        | ServerEvent.ToolEvent(_, _, _, ToolEvent.Started _) ->
            { input with
                IsStreaming = false
                IsRunningTool = true
            }
        | ServerEvent.ToolEvent(_, _, _, ToolEvent.Finished result) ->
            { input with
                IsRunningTool = false
                HasError = result.output.isError
            }
        | ServerEvent.EntryCommitted { event = Event.Compaction _ } ->
            { input with
                CompactCompletedRevision = input.CompactCompletedRevision + 1
            }
        | ServerEvent.MetadataChanged _
        | ServerEvent.ChildStarted _
        | ServerEvent.ChildStopped _
        | ServerEvent.ProcStarted _
        | ServerEvent.ProcStopped _
        | ServerEvent.EntryCommitted _ -> input
        | ServerEvent.QuestionRequired _
        | ServerEvent.ApprovalRequired _ -> { input with HasQuestion = true }
        | ServerEvent.QuestionResolved _
        | ServerEvent.ApprovalResolved _ -> { input with HasQuestion = false }
        | ServerEvent.Error _ -> { input with HasError = true }
        | ServerEvent.Completed { outcome = outcome } ->
            let idle = status SessionStatus.Idle input

            match outcome with
            | Outcome.Finished _ ->
                { idle with
                    HasError = false
                    CompletedTurnRevision = input.CompletedTurnRevision + 1
                }
            | Outcome.Cancelled -> idle
            | Outcome.NeedsUser _ -> { idle with HasQuestion = true }
            | Outcome.Exhausted
            | Outcome.Failed _ -> { idle with HasError = true }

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
    let timeline = AnimationTime.Start(getTimestamp ())
    let mutable identity = None
    let mutable director = AvatarDirector.initial
    let mutable lastActive = timeline.Anchor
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

    member _.Publish(session: SessionId, snapshot: DirectorInput) =
        let timestamp = getTimestamp ()
        let now = timeline.At timestamp
        let nextIdentity = session
        let changed = identity <> Some nextIdentity

        if changed then
            director <- AvatarDirector.initial
            clickRevision <- 0

        if identity.IsNone then
            lastActive <- timestamp

        let observation =
            { snapshot with
                NowSeconds = now
                ClickRevision = clickRevision
                InactivitySeconds = now - timeline.At lastActive
                InactivitySleepSeconds = sleepSeconds
            }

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
