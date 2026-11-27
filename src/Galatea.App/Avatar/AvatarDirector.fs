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
        [ PoseSlot.Natural
          PoseSlot.Ponder
          PoseSlot.Duty
          PoseSlot.Proud
          PoseSlot.Fluster
          PoseSlot.Doze ]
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
        [ DirectorEmotion.Calm
          DirectorEmotion.Cheerful
          DirectorEmotion.Focused
          DirectorEmotion.Thoughtful
          DirectorEmotion.Curious
          DirectorEmotion.Flustered
          DirectorEmotion.Weary
          DirectorEmotion.Sleepy ]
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
        [ EmoteOverlay.NoEmote
          EmoteOverlay.Sweatdrop
          EmoteOverlay.Sparkle
          EmoteOverlay.SleepZzz ]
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
    | FaceDissolve of durationSeconds: float
    | SnappyCut
    | KineticBounce
    | KineticTremble
    | KineticSink
    | KineticSettle

type DirectorInput =
    { NowSeconds: float
      WindowFocused: bool
      Connected: bool
      HasError: bool
      HasDestructiveConfirm: bool
      HasQuestion: bool
      HasSetupPrompt: bool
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
      InactivitySleepSeconds: float }

type DirectorOutput =
    { Pose: PoseSlot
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
      Paused: bool
      DeepConcentration: bool
      WaitingOnProvider: bool
      Action: Galatea.Avatar.Action option
      Speaking: bool }

type StageMotion =
    { OffsetX: int
      OffsetY: int
      DissolveProgress: float32
      PreviousFaceKey: string option }

type PmxDirective =
    { Expression: Expression
      Gaze: Vector2
      Action: Galatea.Avatar.Action option
      Fatigue: float32
      Presence: AvatarPresence
      Speaking: bool }

type private DirectorIntent =
    { Pose: PoseSlot
      Emotion: DirectorEmotion
      Gaze: DirectorGaze
      Emote: EmoteOverlay
      Action: Galatea.Avatar.Action option }

[<RequireQualifiedAccess>]
type private ProudBeat =
    | Click
    | Completion

type DirectorState =
    private
        { Output: DirectorOutput option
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
          LastNowSeconds: float }

module AvatarDirector =
    let initial =
        { Output = None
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
          LastNowSeconds = 0. }

    let private blinkAt now =
        let cycle = int64 (floor (max 0. now / 4.2))
        let phase = max 0. now % 4.2

        let arc elapsed =
            if elapsed >= 0. && elapsed < 0.05 then
                BlinkPhase.HalfClosed
            elif elapsed >= 0.05 && elapsed < 0.16 then
                BlinkPhase.Closed
            elif elapsed >= 0.16 && elapsed < 0.21 then
                BlinkPhase.HalfClosed
            else
                BlinkPhase.Open

        let primary = arc (phase - 3.8)

        if primary <> BlinkPhase.Open then primary
        elif cycle % 4L = 3L then arc (phase - 0.25)
        else BlinkPhase.Open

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
                        0.f }

        let state =
            if now < state.LastNowSeconds then
                { state with
                    Pending = None
                    ThinkingSince = state.ThinkingSince |> Option.map (fun _ -> now)
                    Beat = None
                    ChunkAt = Double.NegativeInfinity
                    Output = state.Output |> Option.map (fun old -> { old with TransitionStartedAt = now }) }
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

        let beat =
            if clicked then
                Some(ProudBeat.Click, now + 2.)
            elif completed then
                Some(ProudBeat.Completion, now + 2.5)
            else
                state.Beat |> Option.filter (fun (_, ends) -> now < ends)

        let active =
            input.IsThinking
            || input.IsRunningTool
            || input.IsExploringWebOrMcp
            || input.IsStreaming
            || input.HasDestructiveConfirm
            || input.HasQuestion
            || input.HasSetupPrompt

        let idleSleep =
            input.InactivitySeconds >= input.InactivitySleepSeconds
            && not active
            && beat.IsNone

        let make pose emotion gaze emote action =
            { Pose = pose
              Emotion = emotion
              Gaze = gaze
              Emote = emote
              Action = action }

        let quietEmotion =
            if input.ContextPressure >= 0.85f then
                DirectorEmotion.Weary
            else
                DirectorEmotion.Calm

        let desired, urgent =
            if not input.WindowFocused then
                make PoseSlot.Doze DirectorEmotion.Sleepy DirectorGaze.Viewer EmoteOverlay.SleepZzz None, true
            elif not input.Connected || input.HasError || input.HasDestructiveConfirm then
                make PoseSlot.Fluster DirectorEmotion.Flustered DirectorGaze.Viewer EmoteOverlay.Sweatdrop None, true
            elif beat |> Option.exists (fun (kind, _) -> kind = ProudBeat.Click) then
                make PoseSlot.Proud DirectorEmotion.Cheerful DirectorGaze.Viewer EmoteOverlay.Sparkle (Some Action.Wave),
                clicked
            elif input.HasQuestion || input.HasSetupPrompt then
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
            elif beat.IsSome then
                make PoseSlot.Proud DirectorEmotion.Cheerful DirectorGaze.Viewer EmoteOverlay.Sparkle (Some Action.Nod),
                true
            elif idleSleep then
                make PoseSlot.Doze DirectorEmotion.Sleepy DirectorGaze.Viewer EmoteOverlay.SleepZzz None, false
            elif input.IsTypingComposer then
                make PoseSlot.Natural quietEmotion DirectorGaze.Composer EmoteOverlay.NoEmote None, false
            elif input.IsBrowsingPanel then
                make PoseSlot.Natural quietEmotion DirectorGaze.Workspace EmoteOverlay.NoEmote None, false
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

        let chosen, pending =
            match state.Intent with
            | None -> desired, None
            | Some _ when urgent || waking || beatEnded -> desired, None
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
            if not speaking || now - chunkAt >= 0.35 then
                LipStep.Closed
            else
                [| LipStep.Closed; LipStep.Small; LipStep.Wide; LipStep.HappyOpen |][lipIndex]

        let deep =
            chosen.Pose = PoseSlot.Ponder
            && input.IsThinking
            && thinkingTime >= 8.
            && thinkingTime <= 20.

        let waiting =
            chosen.Pose = PoseSlot.Ponder && input.IsThinking && thinkingTime > 20.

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

        let poseCurve =
            if chosen.Pose = PoseSlot.Proud then
                TransitionCurve.KineticBounce
            elif chosen.Emotion = DirectorEmotion.Flustered then
                TransitionCurve.KineticTremble
            elif chosen.Pose = PoseSlot.Doze then
                TransitionCurve.KineticSink
            else
                TransitionCurve.KineticSettle

        let kineticRunning (old: DirectorOutput) =
            let duration =
                match old.Transition with
                | TransitionCurve.KineticBounce
                | TransitionCurve.KineticTremble -> 0.15
                | TransitionCurve.KineticSink -> 0.18
                | TransitionCurve.KineticSettle -> 0.11
                | TransitionCurve.FaceDissolve _
                | TransitionCurve.SnappyCut -> 0.

            now - old.TransitionStartedAt < duration

        let transition, started, previous =
            match state.Output with
            | _ when chosen.Pose = PoseSlot.Proud && (clicked || completed) -> TransitionCurve.KineticBounce, now, None
            | None -> poseCurve, now, None
            | Some old when old.Pose <> chosen.Pose -> poseCurve, now, None
            | Some old when kineticRunning old && old.Emotion = chosen.Emotion && old.Lip = lip ->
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
            { Pose = chosen.Pose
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
              Paused = not input.WindowFocused
              DeepConcentration = deep
              WaitingOnProvider = waiting
              Action = chosen.Action
              Speaking = speaking }

        output,
        { Output = Some output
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
          LastNowSeconds = now }

    let nextWakeup (input: DirectorInput) (state: DirectorState) =
        [ for _, _, since in Option.toList state.Pending do
              yield since + 0.6
          for _, ends in Option.toList state.Beat do
              yield ends
          for since in Option.toList state.ThinkingSince do
              yield since + 8.
              yield since + 20.001
          if state.Streaming then
              yield state.ChunkAt + 0.35
          if
              not (
                  input.IsThinking
                  || input.IsRunningTool
                  || input.IsStreaming
                  || input.HasQuestion
                  || input.HasSetupPrompt
                  || input.HasDestructiveConfirm
                  || input.IsTypingComposer
                  || input.IsBrowsingPanel
              )
          then
              yield input.NowSeconds + input.InactivitySleepSeconds - input.InactivitySeconds ]
        |> List.filter (fun deadline -> Double.IsFinite deadline && deadline > input.NowSeconds + 0.0001)
        |> List.sort
        |> List.tryHead

    let evaluateMotion nowSeconds renderMode (output: DirectorOutput) =
        let elapsed = max 0. (nowSeconds - output.TransitionStartedAt)
        let mutable x, y = 0, 0
        let mutable progress = 1.f
        let mutable previous = None

        let interpolate duration (values: float array) =
            let t = min 1. (elapsed / duration) * float (values.Length - 1)
            let i = min (values.Length - 2) (int t)
            int (Math.Round(values[i] + (values[i + 1] - values[i]) * (t - float i)))

        match output.Transition with
        | TransitionCurve.FaceDissolve duration ->
            progress <-
                if duration <= 0. then
                    1.f
                else
                    float32 (Math.Clamp(elapsed / duration, 0., 1.))

            previous <- if progress < 1.f then output.PreviousFaceKey else None
        | TransitionCurve.SnappyCut -> ()
        | TransitionCurve.KineticBounce -> y <- interpolate 0.15 [| 0.; -4.; 1.; 0. |]
        | TransitionCurve.KineticTremble -> x <- interpolate 0.15 [| -3.; 3.; -1.; 0. |]
        | TransitionCurve.KineticSink -> y <- interpolate 0.18 [| 0.; 4. |]
        | TransitionCurve.KineticSettle -> y <- interpolate 0.11 [| 0.; 2.; 0. |]

        let pixels =
            renderMode = AvatarRenderMode.Graphics || renderMode = AvatarRenderMode.Sixel

        { OffsetX = (if pixels then x else 0)
          OffsetY = (if pixels then y else 0)
          DissolveProgress = progress
          PreviousFaceKey = previous }

    let toPmxDirective (output: DirectorOutput) =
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
            | DirectorEmotion.Calm
            | DirectorEmotion.Focused
            | DirectorEmotion.Sleepy -> Expression.Neutral

        { Expression = expression
          Gaze =
            match output.Gaze with
            | DirectorGaze.Viewer -> Vector2.Zero
            | DirectorGaze.Composer -> Vector2(0.f, -0.22f)
            | DirectorGaze.Workspace -> Vector2(0.22f, -0.06f)
            | DirectorGaze.Distant -> Vector2(-0.16f, 0.14f)
          Action = output.Action
          Fatigue = output.ContextFatigue
          Presence =
            if output.Pose = PoseSlot.Doze then
                AvatarPresence.Sleeping
            else
                AvatarPresence.Awake
          Speaking = output.Speaking }
