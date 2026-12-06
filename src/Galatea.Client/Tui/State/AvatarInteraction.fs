namespace Galatea.Tui

open System.Numerics
open Galatea.Avatar
open Galatea.Terminal

[<RequireQualifiedAccess>]
[<NoComparison>]
type AvatarAction =
    | ToggleUiOverlay
    | SetUiHidden of bool
    | ToggleDiagnostics
    | CycleComposition
    | ResetCamera
    | Orbit of yaw: float32 * pitch: float32
    | Drag of rows: int * dx: int * dy: int
    | Zoom of float32
    | SetPan of Vector3

[<NoComparison>]
type AvatarCamera =
    {
        yaw: float32
        pitch: float32
        zoom: float32
        pan: Vector3
        composition: Composition
    }

[<RequireQualifiedAccess>]
type StageDisplay =
    | Companion of CellDisplay
    | Pmx of mode: AvatarRenderMode * preferredGraphics: AvatarDisplay option

[<NoComparison>]
type AvatarInteraction =
    {
        uiHidden: bool
        diagnostics: bool
        graphicsShortcut: AvatarDisplay option
        camera: AvatarCamera
    }

module internal AvatarInteraction =
    let private cameraFromScene (scene: SceneState) =
        {
            yaw = scene.Yaw
            pitch = scene.Pitch
            zoom = scene.Zoom
            pan = scene.Pan
            composition = scene.Composition
        }

    let applyToScene avatar (scene: SceneState) =
        { scene with
            Yaw = avatar.camera.yaw
            Pitch = avatar.camera.pitch
            Zoom = avatar.camera.zoom
            Pan = avatar.camera.pan
            Composition = avatar.camera.composition
        }

    let automaticGraphics (capabilities: TerminalCapabilities option) =
        match capabilities with
        | Some caps when not caps.RemoteSession && not caps.Multiplexed ->
            if caps.KittyGraphics then Some AvatarDisplay.Kitty
            elif caps.Sixel then Some AvatarDisplay.Sixel
            else None
        | _ -> None

    let private renderMode display automatic =
        match display with
        | AvatarDisplay.Auto -> automatic |> Option.defaultValue (AvatarRenderMode.Cell CellDisplay.Chars)
        | AvatarDisplay.Cell display -> AvatarRenderMode.Cell display
        | AvatarDisplay.Kitty -> AvatarRenderMode.Graphics
        | AvatarDisplay.Sixel -> AvatarRenderMode.Sixel

    let initial =
        {
            uiHidden = false
            diagnostics = false
            graphicsShortcut = None
            camera = cameraFromScene Scene.initial
        }

    let display preferred (pmx: AvatarOptions option) (companion: CompanionOptions) =
        match pmx with
        | None -> StageDisplay.Companion companion.Display
        | Some options ->
            let preferred =
                match options.Display with
                | AvatarDisplay.Kitty
                | AvatarDisplay.Sixel -> Some options.Display
                | _ -> preferred

            StageDisplay.Pmx(
                renderMode options.Display (Option.map (fun mode -> renderMode mode None) preferred),
                preferred
            )

    let nextPmxDisplay current preferred =
        match current with
        | AvatarRenderMode.Cell CellDisplay.Braille -> defaultArg preferred (AvatarDisplay.Cell CellDisplay.Chars)
        | AvatarRenderMode.Cell display -> AvatarDisplay.Cell display.Next
        | AvatarRenderMode.Graphics
        | AvatarRenderMode.Sixel -> AvatarDisplay.Cell CellDisplay.Chars

    let update action avatar =
        let camera = avatar.camera

        let changeCamera change =
            { avatar with
                camera = applyToScene avatar Scene.initial |> change |> cameraFromScene
            }

        match action with
        | AvatarAction.ToggleUiOverlay ->
            { avatar with
                uiHidden = not avatar.uiHidden
            }
        | AvatarAction.SetUiHidden hidden -> { avatar with uiHidden = hidden }
        | AvatarAction.ToggleDiagnostics ->
            { avatar with
                diagnostics = not avatar.diagnostics
            }
        | AvatarAction.CycleComposition ->
            let composition =
                match camera.composition with
                | Composition.UpperBody -> Composition.Close
                | Composition.Close -> Composition.Full
                | Composition.Full -> Composition.UpperBody

            { avatar with
                camera =
                    { camera with
                        composition = composition
                        zoom = 1.f
                        pan = Vector3.Zero
                        pitch = 0.f
                    }
            }
        | AvatarAction.ResetCamera ->
            { avatar with
                camera = cameraFromScene Scene.initial
            }
        | AvatarAction.Orbit(yaw, pitch) ->
            let zoom = max 1.f camera.zoom
            changeCamera (CameraInput.orbit (yaw / zoom) (pitch / zoom))
        | AvatarAction.Drag(rows, dx, dy) -> changeCamera (CameraInput.drag rows dx dy)
        | AvatarAction.Zoom notches -> changeCamera (CameraInput.zoom notches)
        | AvatarAction.SetPan pan ->
            { avatar with
                camera = { camera with pan = pan }
            }
