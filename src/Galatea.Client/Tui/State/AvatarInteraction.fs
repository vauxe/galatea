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
    | ConfigureGraphics of preferred: AvatarDisplay option * automatic: AvatarRenderMode option
    | ApplyOptions of previous: AvatarOptions * next: AvatarOptions * capabilities: TerminalCapabilities option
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
        color: StageColor
        display: StageDisplay
        camera: AvatarCamera
    }

    member this.mode =
        match this.display with
        | StageDisplay.Pmx(mode, _) -> mode
        | StageDisplay.Companion display -> AvatarRenderMode.Cell display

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
            Mode = avatar.mode
            Color = avatar.color
        }

    let private automaticGraphics (capabilities: TerminalCapabilities option) =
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

    let private graphicsMode display capabilities =
        match display with
        | AvatarDisplay.Kitty
        | AvatarDisplay.Sixel -> Some display
        | _ -> automaticGraphics capabilities

    let private automaticMode capabilities =
        automaticGraphics capabilities
        |> Option.map (fun display -> renderMode display None)

    let private createStage display color =
        {
            uiHidden = false
            diagnostics = false
            color = color
            display = display
            camera = cameraFromScene Scene.initial
        }

    let private pmxDisplay display caps =
        StageDisplay.Pmx(renderMode display (automaticMode caps), graphicsMode display caps)

    let create (options: AvatarOptions) =
        createStage (pmxDisplay options.Display None) options.Color

    let createCompanion (options: CompanionOptions) =
        createStage (StageDisplay.Companion options.Display) options.Color

    let configureGraphics (options: AvatarOptions) capabilities =
        let capabilities = Some capabilities

        let automatic =
            match options.Display with
            | AvatarDisplay.Auto -> Some(renderMode options.Display (automaticMode capabilities))
            | _ -> None

        AvatarAction.ConfigureGraphics(graphicsMode options.Display capabilities, automatic)

    let nextPmxDisplay current preferred =
        match current with
        | AvatarRenderMode.Cell CellDisplay.Braille -> defaultArg preferred (AvatarDisplay.Cell CellDisplay.Chars)
        | AvatarRenderMode.Cell display -> AvatarDisplay.Cell display.Next
        | AvatarRenderMode.Graphics
        | AvatarRenderMode.Sixel -> AvatarDisplay.Cell CellDisplay.Chars

    let commitPmxOptions (options: AvatarOptions) avatar =
        match avatar.display with
        | StageDisplay.Pmx(current, preferred) ->
            { avatar with
                display = StageDisplay.Pmx(renderMode options.Display (Some current), preferred)
                color = options.Color
            }
        | StageDisplay.Companion _ -> avatar

    let commitCompanionOptions (options: CompanionOptions) avatar =
        match avatar.display with
        | StageDisplay.Companion _ ->
            { avatar with
                display = StageDisplay.Companion options.Display
                color = options.Color
            }
        | StageDisplay.Pmx _ -> avatar

    let graphicsCapabilitiesChanged (previous: TerminalCapabilities) (next: TerminalCapabilities) =
        previous.KittyGraphics <> next.KittyGraphics
        || previous.Sixel <> next.Sixel
        || previous.RemoteSession <> next.RemoteSession
        || previous.Multiplexed <> next.Multiplexed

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
        | AvatarAction.ConfigureGraphics(preferred, automatic) ->
            match avatar.display with
            | StageDisplay.Pmx(current, _) ->
                { avatar with
                    display = StageDisplay.Pmx(defaultArg automatic current, preferred)
                }
            | StageDisplay.Companion _ -> avatar
        | AvatarAction.ApplyOptions(previous, next, capabilities) ->
            { avatar with
                color = next.Color
                display =
                    if next.Display = previous.Display then
                        avatar.display
                    else
                        pmxDisplay next.Display capabilities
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
