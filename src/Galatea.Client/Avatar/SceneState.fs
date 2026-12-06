namespace Galatea.Avatar

open System
open System.Numerics

[<RequireQualifiedAccess>]
type Composition =
    | Full
    | UpperBody
    | Close

[<RequireQualifiedAccess>]
type Action =
    | Idle
    | Wave
    | Nod
    | Dance

[<RequireQualifiedAccess>]
type Expression =
    | Neutral
    | Happy
    | Surprise
    | Shy
    | Troubled

[<RequireQualifiedAccess>]
type AvatarRenderMode =
    | Cell of CellDisplay
    | Graphics
    | Sixel

[<RequireQualifiedAccess>]
type AvatarPresence =
    | Awake
    | Sleeping

[<NoComparison>]
type SceneState =
    {
        Time: float
        Yaw: float32
        Pitch: float32
        Zoom: float32
        Pan: Vector3
        Composition: Composition
        Action: Action
        ActionStart: float
        Presence: AvatarPresence
        PresenceStart: float
        PresenceFrom: float32
        Expression: Expression
        SpeakingUntil: float
        Gaze: Vector2
        Fatigue: float32
        Mode: AvatarRenderMode
        Color: StageColor
        BackdropColor: uint32
        ForegroundColor: uint32
    }

    member this.Visual =
        struct (this.Mode, this.Color, this.BackdropColor, this.ForegroundColor)

module SceneState =
    let private nodDuration = 2.5

    let internal smoothStep (value: float32) =
        let u = Math.Clamp(value, 0.f, 1.f)
        u * u * (3.f - 2.f * u)

    let internal actionEndsAt (state: SceneState) =
        match state.Action with
        | Action.Idle -> Double.NegativeInfinity
        | Action.Dance -> Double.PositiveInfinity
        | Action.Wave -> state.ActionStart + 4.
        | Action.Nod -> state.ActionStart + nodDuration

    let internal actionWeight (state: SceneState) =
        let elapsed = float32 (state.Time - state.ActionStart)

        let envelope duration =
            Math.Clamp(elapsed / 0.35f, 0.f, 1.f)
            * Math.Clamp((duration - elapsed) / 0.5f, 0.f, 1.f)

        match state.Action with
        | Action.Idle
        | Action.Dance -> 0.f
        | Action.Wave -> envelope 3.8f
        | Action.Nod -> envelope (float32 nodDuration) |> smoothStep

module AvatarPresence =
    let internal sleepSettlesAfter = 2.4f
    let internal wakeSettlesAfter = 1.25

    let internal elapsed (state: SceneState) =
        float32 (max 0. (state.Time - state.PresenceStart))

    let sleepWeight (state: SceneState) =
        let seconds = elapsed state

        match state.Presence with
        | AvatarPresence.Sleeping ->
            state.PresenceFrom
            + (1.f - state.PresenceFrom) * SceneState.smoothStep (seconds / sleepSettlesAfter)
        | AvatarPresence.Awake ->
            let remaining = 1.f - min 1.f (seconds / 1.15f)
            state.PresenceFrom * remaining * remaining * remaining

    let internal isSettledSleep state =
        state.Presence = AvatarPresence.Sleeping && elapsed state >= sleepSettlesAfter

    let internal atTime time sleepAt (state: SceneState) =
        let state =
            if state.Presence = AvatarPresence.Awake && time >= sleepAt then
                { state with
                    Time = time
                    Presence = AvatarPresence.Sleeping
                    PresenceStart = sleepAt
                    PresenceFrom = sleepWeight { state with Time = sleepAt }
                }
            else
                { state with Time = time }

        if isSettledSleep state then
            { state with
                Time = state.PresenceStart + float sleepSettlesAfter
            }
        else
            state

module CameraInput =
    let private pitchLimit = 89.f * MathF.PI / 180.f

    let orbit horizontal vertical (state: SceneState) =
        { state with
            Yaw = MathF.IEEERemainder(state.Yaw - horizontal, MathF.Tau)
            Pitch = Math.Clamp(state.Pitch - vertical, -pitchLimit, pitchLimit)
        }

    /// Terminal cells use an assumed height-to-width ratio of two.
    /// Scale both axes by physical stage height, with finer control at higher zoom.
    let drag stageRows deltaColumns deltaRows state =
        let radiansPerRow =
            MathF.Tau * 0.3f / (float32 (max 1 stageRows) * max 1.f state.Zoom)

        orbit (float32 deltaColumns * 0.5f * radiansPerRow) (float32 deltaRows * radiansPerRow) state

    /// Positive notches move toward the current target; inverse notches undo the same ratio.
    let zoom notches (state: SceneState) =
        { state with
            Zoom = Math.Clamp(state.Zoom * MathF.Pow(1.08f, notches), 0.12f, 1.6f)
        }
