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

[<RequireQualifiedAccess>]
type AvatarRenderMode =
    | Full
    | Braille
    | Graphics
    | Sixel

type SceneState =
    { Time: float
      Yaw: float32
      Pitch: float32
      Zoom: float32
      Pan: Vector3
      Composition: Composition
      Action: Action
      ActionStart: float
      Expression: Expression
      SpeakingUntil: float
      Gaze: Vector2
      Light: int
      Mode: AvatarRenderMode }

module CameraInput =
    let private pitchLimit = 89.f * MathF.PI / 180.f

    let orbit horizontal vertical (state: SceneState) =
        { state with
            Yaw = MathF.IEEERemainder(state.Yaw - horizontal, MathF.Tau)
            Pitch = Math.Clamp(state.Pitch - vertical, -pitchLimit, pitchLimit) }

    /// Terminal cells use an assumed height-to-width ratio of two.
    /// Scale both axes by physical stage height, with finer control at higher zoom.
    let drag stageRows deltaColumns deltaRows state =
        let radiansPerRow =
            MathF.Tau * 0.3f / (float32 (max 1 stageRows) * max 1.f state.Zoom)

        orbit (float32 deltaColumns * 0.5f * radiansPerRow) (float32 deltaRows * radiansPerRow) state

    /// Positive notches move toward the current target; inverse notches undo the same ratio.
    let zoom notches (state: SceneState) =
        { state with
            Zoom = Math.Clamp(state.Zoom * MathF.Pow(1.08f, notches), 0.12f, 1.6f) }
