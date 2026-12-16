namespace Galatea.Avatar

open System
open System.Numerics

[<RequireQualifiedAccess>]
type PoseSlot =
    | Natural
    | Ponder
    | Duty
    | Proud
    | Fluster
    | Doze

module PoseSlot =
    let key =
        function
        | PoseSlot.Natural -> "natural"
        | PoseSlot.Ponder -> "ponder"
        | PoseSlot.Duty -> "duty"
        | PoseSlot.Proud -> "proud"
        | PoseSlot.Fluster -> "fluster"
        | PoseSlot.Doze -> "doze"

    let tryParse value =
        [
            PoseSlot.Natural
            PoseSlot.Ponder
            PoseSlot.Duty
            PoseSlot.Proud
            PoseSlot.Fluster
            PoseSlot.Doze
        ]
        |> List.tryFind (fun item -> key item = value)

[<RequireQualifiedAccess>]
type DirectorEmotion =
    | Calm
    | Cheerful
    | Focused
    | Thoughtful
    | Curious
    | Flustered
    | Weary
    | Sleepy

module DirectorEmotion =
    let key =
        function
        | DirectorEmotion.Calm -> "calm"
        | DirectorEmotion.Cheerful -> "cheerful"
        | DirectorEmotion.Focused -> "focused"
        | DirectorEmotion.Thoughtful -> "thoughtful"
        | DirectorEmotion.Curious -> "curious"
        | DirectorEmotion.Flustered -> "flustered"
        | DirectorEmotion.Weary -> "weary"
        | DirectorEmotion.Sleepy -> "sleepy"

    let tryParse value =
        [
            DirectorEmotion.Calm
            DirectorEmotion.Cheerful
            DirectorEmotion.Focused
            DirectorEmotion.Thoughtful
            DirectorEmotion.Curious
            DirectorEmotion.Flustered
            DirectorEmotion.Weary
            DirectorEmotion.Sleepy
        ]
        |> List.tryFind (fun item -> key item = value)

[<RequireQualifiedAccess>]
type DirectorGaze =
    | Viewer
    | Composer
    | Workspace
    | Distant

[<RequireQualifiedAccess>]
type EmoteOverlay =
    | NoEmote
    | Sweatdrop
    | Sparkle
    | SleepZzz

module EmoteOverlay =
    let key =
        function
        | EmoteOverlay.NoEmote -> "none"
        | EmoteOverlay.Sweatdrop -> "sweatdrop"
        | EmoteOverlay.Sparkle -> "sparkle"
        | EmoteOverlay.SleepZzz -> "sleep_zzz"

    let tryParse value =
        [
            EmoteOverlay.NoEmote
            EmoteOverlay.Sweatdrop
            EmoteOverlay.Sparkle
            EmoteOverlay.SleepZzz
        ]
        |> List.tryFind (fun item -> key item = value)

[<RequireQualifiedAccess>]
type BlinkPhase =
    | Open
    | HalfClosed
    | Closed

[<RequireQualifiedAccess>]
type LipStep =
    | Closed
    | Small
    | Wide
    | HappyOpen

[<RequireQualifiedAccess>]
type TransitionCurve =
    | PoseCut of holdSeconds: float
    | FaceDissolve of durationSeconds: float
    | SnappyCut

[<RequireQualifiedAccess>]
type SetupCue =
    | Waiting
    | Error
    | Completed of secondsRemaining: float

type DirectorInput =
    {
        NowSeconds: float
        Connected: bool
        HasError: bool
        HasDestructiveConfirm: bool
        HasQuestion: bool
        HasSetupPrompt: bool
        SetupCue: SetupCue option
        IsThinking: bool
        IsRunningTool: bool
        IsExploringWebOrMcp: bool
        IsStreaming: bool
        StreamingChunkCount: int
        IsTypingComposer: bool
        IsBrowsingPanel: bool
        ContextPressure: float32
        LastTurnDurationSeconds: float
        LastTurnToolCount: int
        CompletedTurnRevision: int
        CompactCompletedRevision: int
        ClickRevision: int
        InactivitySeconds: float
        CacheAgeSeconds: float option
        CacheWarnSeconds: float
        InactivitySleepSeconds: float
    }

type DirectorOutput =
    {
        Pose: PoseSlot
        Emotion: DirectorEmotion
        Gaze: DirectorGaze
        Emote: EmoteOverlay
        Blink: BlinkPhase
        Lip: LipStep
        Transition: TransitionCurve
        TransitionStartedAt: float
        PreviousFaceKey: string option
        FaceKey: string
        ContextFatigue: float32
        DeepConcentration: bool
        Action: Galatea.Avatar.Action option
        Speaking: bool
    }


[<NoComparison>]
type ModelDirective =
    {
        Expression: Expression
        Gaze: Vector2
        Action: Galatea.Avatar.Action option
        Fatigue: float32
        Speaking: bool
    }

type private DirectorIntent =
    {
        Pose: PoseSlot
        Emotion: DirectorEmotion
        Gaze: DirectorGaze
        Emote: EmoteOverlay
        Action: Galatea.Avatar.Action option
    }

[<RequireQualifiedAccess>]
type private ProudBeat =
    | Click
    | Completion

type DirectorState =
    private
        {
            Output: DirectorOutput option
            Intent: DirectorIntent option
            Pending: (PoseSlot * DirectorEmotion * float) option
            ThinkingSince: float option
            Beat: (ProudBeat * float) option
            ClickRevision: int
            CompletedRevision: int
            CompactRevision: int
            Streaming: bool
            ChunkCount: int
            LipIndex: int
            ChunkAt: float
            LastNowSeconds: float
        }

module AvatarDirector =
    let internal defaultSleepSeconds = 300.

    let isActive (input: DirectorInput) =
        not input.Connected
        || input.HasError
        || input.HasDestructiveConfirm
        || input.HasQuestion
        || input.HasSetupPrompt
        || input.SetupCue.IsSome
        || input.IsThinking
        || input.IsRunningTool
        || input.IsExploringWebOrMcp
        || input.IsStreaming
        || input.IsTypingComposer
        || input.IsBrowsingPanel

    let initial =
        {
            Output = None
            Intent = None
            Pending = None
            ThinkingSince = None
            Beat = None
            ClickRevision = 0
            CompletedRevision = 0
            CompactRevision = 0
            Streaming = false
            ChunkCount = 0
            LipIndex = 0
            ChunkAt = Double.NegativeInfinity
            LastNowSeconds = 0.
        }

    let private blinkPeriod = 4.2
    let private doubleBlinkEvery = 4L
    let private lipSilenceSeconds = 0.35

    let private blinkArc start =
        let halfClosed = 0.05
        let closed = 0.11

        [
            start, BlinkPhase.HalfClosed
            start + halfClosed, BlinkPhase.Closed
            start + (halfClosed + closed), BlinkPhase.HalfClosed
            start + (halfClosed + closed + halfClosed), BlinkPhase.Open
        ]

    let private singleBlink = blinkArc 3.8
    let private doubleBlink = blinkArc 0.25 @ singleBlink

    let private blinkCycle now =
        int64 (floor (max 0. now / blinkPeriod))

    let private blinkChanges cycle =
        if cycle % doubleBlinkEvery = doubleBlinkEvery - 1L then
            doubleBlink
        else
            singleBlink

    let private blinkAt now =
        let cycle = blinkCycle now
        let started = float cycle * blinkPeriod

        blinkChanges cycle
        |> List.tryFindBack (fun (offset, _) -> started + offset <= now)
        |> Option.map snd
        |> Option.defaultValue BlinkPhase.Open

    let nextBlinkWakeup (now: float) (output: DirectorOutput) : float option =
        if output.Pose = PoseSlot.Doze || output.DeepConcentration then
            None
        else
            let cycle = blinkCycle now

            let nextChange cycle =
                let started = float cycle * blinkPeriod

                blinkChanges cycle
                |> List.tryPick (fun (offset, _) ->
                    let deadline = started + offset
                    if deadline > now then Some deadline else None)

            nextChange cycle |> Option.orElseWith (fun () -> nextChange (cycle + 1L))

    let private fatigue pressure =
        if pressure <= 0.55f then
            0.f
        elif pressure < 0.85f then
            (pressure - 0.55f) / 0.30f * 0.45f
        elif pressure < 0.92f then
            0.45f + (pressure - 0.85f) / 0.07f * 0.30f
        elif pressure >= 1.f then
            1.f
        else
            0.75f + (pressure - 0.92f) / 0.08f * 0.25f

    let step (input: DirectorInput) (state: DirectorState) =
        let now =
            if Double.IsFinite input.NowSeconds then
                input.NowSeconds
            else
                state.LastNowSeconds

        let input =
            { input with
                NowSeconds = now
                ContextPressure =
                    if Single.IsFinite input.ContextPressure then
                        Math.Clamp(input.ContextPressure, 0.f, 1.f)
                    else
                        0.f
            }

        let state =
            if now < state.LastNowSeconds then
                { state with
                    Pending = None
                    ThinkingSince = state.ThinkingSince |> Option.map (fun _ -> now)
                    Beat = None
                    ChunkAt = Double.NegativeInfinity
                    Output = state.Output |> Option.map (fun old -> { old with TransitionStartedAt = now })
                }
            else
                state

        let clicked = input.ClickRevision > state.ClickRevision

        let completed =
            input.CompactCompletedRevision > state.CompactRevision
            || (input.CompletedTurnRevision > state.CompletedRevision
                && (input.LastTurnDurationSeconds >= 3. || input.LastTurnToolCount >= 2))

        let thinkingSince =
            if input.IsThinking then
                Some(defaultArg state.ThinkingSince now)
            else
                None

        let thinkingTime =
            thinkingSince
            |> Option.map (fun start -> max 0. (now - start))
            |> Option.defaultValue 0.

        let idleSleep =
            input.InactivitySeconds >= input.InactivitySleepSeconds
            && not (isActive input)
            && not clicked

        let beat =
            if idleSleep then
                None
            elif clicked then
                Some(ProudBeat.Click, now + 2.)
            elif completed then
                Some(ProudBeat.Completion, now + 2.5)
            else
                state.Beat |> Option.filter (fun (_, ends) -> now < ends)

        let cacheExpiring =
            input.CacheAgeSeconds
            |> Option.exists (fun age -> age >= input.CacheWarnSeconds && age < input.InactivitySleepSeconds)

        let make pose emotion gaze emote action =
            {
                Pose = pose
                Emotion = emotion
                Gaze = gaze
                Emote = emote
                Action = action
            }

        let quietEmotion =
            if input.ContextPressure >= 0.85f then
                DirectorEmotion.Weary
            else
                DirectorEmotion.Calm

        let quietGaze =
            if input.IsTypingComposer then DirectorGaze.Composer
            elif input.IsBrowsingPanel then DirectorGaze.Workspace
            else DirectorGaze.Viewer

        let desired, urgent =
            if
                input.SetupCue = Some SetupCue.Error
                || not input.Connected
                || input.HasError
                || input.HasDestructiveConfirm
            then
                make PoseSlot.Fluster DirectorEmotion.Flustered DirectorGaze.Viewer EmoteOverlay.Sweatdrop None, true
            elif input.SetupCue = Some SetupCue.Waiting then
                make PoseSlot.Ponder DirectorEmotion.Thoughtful DirectorGaze.Distant EmoteOverlay.NoEmote None, true
            elif
                (match input.SetupCue with
                 | Some(SetupCue.Completed _) -> true
                 | _ -> false)
            then
                make PoseSlot.Proud DirectorEmotion.Cheerful DirectorGaze.Viewer EmoteOverlay.Sparkle (Some Action.Nod),
                true
            elif beat |> Option.exists (fun (kind, _) -> kind = ProudBeat.Click) then
                make PoseSlot.Proud DirectorEmotion.Cheerful DirectorGaze.Viewer EmoteOverlay.Sparkle (Some Action.Wave),
                clicked
            elif input.HasQuestion || (input.HasSetupPrompt && not cacheExpiring) then
                make
                    PoseSlot.Natural
                    DirectorEmotion.Curious
                    DirectorGaze.Viewer
                    EmoteOverlay.NoEmote
                    (if input.HasQuestion then Some Action.Nod else None),
                input.HasQuestion
            elif input.IsStreaming then
                make
                    PoseSlot.Natural
                    (if input.ContextPressure >= 0.85f then
                         DirectorEmotion.Calm
                     else
                         DirectorEmotion.Cheerful)
                    DirectorGaze.Viewer
                    EmoteOverlay.NoEmote
                    None,
                not state.Streaming
            elif input.IsExploringWebOrMcp then
                make PoseSlot.Duty DirectorEmotion.Curious DirectorGaze.Workspace EmoteOverlay.NoEmote None, false
            elif input.IsRunningTool then
                make PoseSlot.Duty DirectorEmotion.Focused DirectorGaze.Workspace EmoteOverlay.NoEmote None, false
            elif input.IsThinking then
                make
                    PoseSlot.Ponder
                    DirectorEmotion.Thoughtful
                    DirectorGaze.Distant
                    (if thinkingTime > 20. then
                         EmoteOverlay.Sweatdrop
                     else
                         EmoteOverlay.NoEmote)
                    None,
                false
            elif idleSleep then
                make PoseSlot.Doze DirectorEmotion.Sleepy DirectorGaze.Viewer EmoteOverlay.SleepZzz None, true
            elif beat.IsSome then
                make PoseSlot.Proud DirectorEmotion.Cheerful DirectorGaze.Viewer EmoteOverlay.Sparkle (Some Action.Nod),
                true
            elif cacheExpiring then
                make PoseSlot.Natural DirectorEmotion.Sleepy quietGaze EmoteOverlay.Sweatdrop None, false
            elif quietGaze <> DirectorGaze.Viewer then
                make PoseSlot.Natural quietEmotion quietGaze EmoteOverlay.NoEmote None, false
            elif input.ContextPressure >= 0.92f then
                make PoseSlot.Fluster DirectorEmotion.Weary DirectorGaze.Viewer EmoteOverlay.Sweatdrop None, false
            else
                let emotion =
                    if input.ContextPressure >= 0.85f then
                        DirectorEmotion.Weary
                    elif input.ContextPressure >= 0.55f then
                        DirectorEmotion.Focused
                    else
                        DirectorEmotion.Calm

                make PoseSlot.Natural emotion DirectorGaze.Viewer EmoteOverlay.NoEmote None, false

        let waking =
            state.Intent
            |> Option.exists (fun old -> old.Pose = PoseSlot.Doze && desired.Pose <> PoseSlot.Doze)

        let beatEnded = state.Beat.IsSome && beat.IsNone

        let isCacheCue intent =
            intent.Pose = PoseSlot.Natural && intent.Emotion = DirectorEmotion.Sleepy

        let chosen, pending =
            match state.Intent with
            | None -> desired, None
            | Some _ when urgent || waking || beatEnded -> desired, None
            | Some old when isCacheCue old <> isCacheCue desired -> desired, None
            | Some old when old.Pose = desired.Pose && old.Emotion = desired.Emotion -> desired, None
            | Some old ->
                match state.Pending with
                | Some(pose, emotion, since) when pose = desired.Pose && emotion = desired.Emotion ->
                    if now - since >= 0.6 then
                        desired, None
                    else
                        old, state.Pending
                | _ -> old, Some(desired.Pose, desired.Emotion, now)

        let selectedStreaming =
            input.IsStreaming
            && desired.Pose = PoseSlot.Natural
            && desired.Emotion <> DirectorEmotion.Curious
            && desired.Action.IsNone

        let chunkChanged =
            selectedStreaming
            && input.StreamingChunkCount > (if state.Streaming then state.ChunkCount else 0)

        let lipIndex =
            if not selectedStreaming then
                0
            elif chunkChanged then
                let count =
                    int64 input.StreamingChunkCount
                    - int64 (if state.Streaming then state.ChunkCount else 0)

                ((if state.Streaming then state.LipIndex else 0) + int (count % 4L)) % 4
            else if state.Streaming then
                state.LipIndex
            else
                0

        let chunkAt = if chunkChanged then now else state.ChunkAt
        let speaking = selectedStreaming

        let lip =
            if not speaking || now - chunkAt >= lipSilenceSeconds then
                LipStep.Closed
            else
                [| LipStep.Closed; LipStep.Small; LipStep.Wide; LipStep.HappyOpen |][lipIndex]

        let deep =
            chosen.Pose = PoseSlot.Ponder
            && input.IsThinking
            && thinkingTime >= 8.
            && thinkingTime <= 20.

        let blink =
            if chosen.Pose = PoseSlot.Doze || deep then
                BlinkPhase.Closed
            else
                blinkAt now

        let faceKey =
            let suffix =
                match lip with
                | LipStep.Small -> "lip_small"
                | LipStep.Wide -> "lip_wide"
                | LipStep.HappyOpen -> "lip_happy_open"
                | LipStep.Closed ->
                    match blink with
                    | BlinkPhase.Open -> "open"
                    | BlinkPhase.HalfClosed -> "half"
                    | BlinkPhase.Closed -> "closed"

            DirectorEmotion.key chosen.Emotion + "_" + suffix

        // 3D animation uses the pose beat start to retrigger actions, including a second poke while already proud.
        let poseCut =
            if chosen.Pose = PoseSlot.Proud || chosen.Emotion = DirectorEmotion.Flustered then
                TransitionCurve.PoseCut 0.15
            elif chosen.Pose = PoseSlot.Doze then
                TransitionCurve.PoseCut 0.18
            else
                TransitionCurve.PoseCut 0.11

        let poseBeatActive (old: DirectorOutput) =
            match old.Transition with
            | TransitionCurve.PoseCut hold -> now - old.TransitionStartedAt < hold
            | _ -> false

        let transition, started, previous =
            match state.Output with
            | _ when chosen.Pose = PoseSlot.Proud && (clicked || completed) -> poseCut, now, None
            | None -> poseCut, now, None
            | Some old when old.Pose <> chosen.Pose -> poseCut, now, None
            | Some old when poseBeatActive old && old.Emotion = chosen.Emotion && old.Lip = lip ->
                old.Transition, old.TransitionStartedAt, None
            | Some old when old.FaceKey <> faceKey ->
                if
                    urgent
                    || chosen.Emotion = DirectorEmotion.Curious
                    || chosen.Emotion = DirectorEmotion.Flustered
                    || old.Blink <> blink
                    || old.Lip <> lip
                then
                    TransitionCurve.SnappyCut, now, None
                else
                    TransitionCurve.FaceDissolve 0.12, now, Some old.FaceKey
            | Some old -> old.Transition, old.TransitionStartedAt, old.PreviousFaceKey

        let output =
            {
                Pose = chosen.Pose
                Emotion = chosen.Emotion
                Gaze = chosen.Gaze
                Emote = chosen.Emote
                Blink = blink
                Lip = lip
                Transition = transition
                TransitionStartedAt = started
                PreviousFaceKey = previous
                FaceKey = faceKey
                ContextFatigue = fatigue input.ContextPressure
                DeepConcentration = deep
                Action = chosen.Action
                Speaking = speaking
            }

        output,
        {
            Output = Some output
            Intent = Some chosen
            Pending = pending
            ThinkingSince = thinkingSince
            Beat = beat
            ClickRevision = input.ClickRevision
            CompletedRevision = input.CompletedTurnRevision
            CompactRevision = input.CompactCompletedRevision
            Streaming = selectedStreaming
            ChunkCount = input.StreamingChunkCount
            LipIndex = lipIndex
            ChunkAt = chunkAt
            LastNowSeconds = now
        }

    let internal isLipSilent now (state: DirectorState) =
        now - state.ChunkAt >= lipSilenceSeconds

    let nextWakeup (input: DirectorInput) (state: DirectorState) =
        [
            match input.SetupCue with
            | Some(SetupCue.Completed remaining) -> yield input.NowSeconds + remaining
            | _ -> ()
            for _, _, since in Option.toList state.Pending do
                yield since + 0.6
            for _, ends in Option.toList state.Beat do
                yield ends
            for since in Option.toList state.ThinkingSince do
                yield since + 8.
                yield since + 20.001
            if state.Streaming then
                yield state.ChunkAt + lipSilenceSeconds
            for age in Option.toList input.CacheAgeSeconds do
                yield input.NowSeconds + (input.CacheWarnSeconds - age)
                yield input.NowSeconds + (input.InactivitySleepSeconds - age)
            if not (isActive input) then
                yield input.NowSeconds + (input.InactivitySleepSeconds - input.InactivitySeconds)
        ]
        |> List.filter (fun deadline -> Double.IsFinite deadline && deadline > input.NowSeconds)
        |> List.sort
        |> List.tryHead

    let faceDissolve nowSeconds (output: DirectorOutput) =
        match output.Transition with
        | TransitionCurve.FaceDissolve duration ->
            let progress =
                float32 (Math.Clamp((nowSeconds - output.TransitionStartedAt) / duration, 0., 1.))

            progress, (if progress < 1.f then output.PreviousFaceKey else None)
        | TransitionCurve.PoseCut _
        | TransitionCurve.SnappyCut -> 1.f, None

    let toModelDirective (output: DirectorOutput) =
        let cacheCue =
            output.Pose = PoseSlot.Natural && output.Emotion = DirectorEmotion.Sleepy

        let expression =
            match output.Emotion with
            | DirectorEmotion.Cheerful -> Expression.Happy
            // Curiosity is a gentle neutral look for setup/exploration; a question adds a welcoming nod.
            | DirectorEmotion.Curious ->
                if output.Action = Some Action.Nod then
                    Expression.Happy
                else
                    Expression.Neutral
            | DirectorEmotion.Thoughtful
            | DirectorEmotion.Flustered
            | DirectorEmotion.Weary -> Expression.Troubled
            | DirectorEmotion.Sleepy when cacheCue -> Expression.Troubled
            | DirectorEmotion.Calm
            | DirectorEmotion.Focused
            | DirectorEmotion.Sleepy -> Expression.Neutral

        {
            Expression = expression
            Gaze =
                match output.Gaze with
                | DirectorGaze.Viewer -> Vector2.Zero
                | DirectorGaze.Composer -> Vector2(0.f, -0.22f)
                | DirectorGaze.Workspace -> Vector2(0.22f, -0.06f)
                | DirectorGaze.Distant -> Vector2(-0.16f, 0.14f)
            Action = output.Action
            Fatigue =
                if cacheCue then
                    max output.ContextFatigue 0.65f
                else
                    output.ContextFatigue
            Speaking = output.Speaking
        }
