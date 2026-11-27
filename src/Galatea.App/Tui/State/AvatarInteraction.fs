namespace Galatea.Tui

open System.Numerics
open Galatea.Avatar
open Galatea.Terminal

[<RequireQualifiedAccess>]
type AvatarAction =
    | ToggleUiOverlay
    | SetUiHidden of bool
    | ToggleDiagnostics
    | TogglePause
    | CycleRenderMode
    | ConfigureGraphics of preferred: AvatarRenderMode * automatic: AvatarRenderMode option
    | ApplyDisplay of previous: AvatarDisplay * next: AvatarDisplay * capabilities: TerminalCapabilities option
    | ApplyOptions of previous: AvatarOptions * next: AvatarOptions * capabilities: TerminalCapabilities option
    | CycleComposition
    | ResetCamera
    | Orbit of yaw: float32 * pitch: float32
    | Drag of rows: int * dx: int * dy: int
    | Zoom of float32
    | SetPan of Vector3

type AvatarCamera =
    { yaw: float32
      pitch: float32
      zoom: float32
      pan: Vector3
      composition: Composition }

type AvatarInteraction =
    { uiHidden: bool
      diagnostics: bool
      paused: bool
      mode: AvatarRenderMode
      graphicsMode: AvatarRenderMode
      camera: AvatarCamera }

module internal AvatarInteraction =
    let private cameraFromScene (scene: SceneState) =
        { yaw = scene.Yaw
          pitch = scene.Pitch
          zoom = scene.Zoom
          pan = scene.Pan
          composition = scene.Composition }

    let applyToScene avatar (scene: SceneState) =
        { scene with
            Yaw = avatar.camera.yaw
            Pitch = avatar.camera.pitch
            Zoom = avatar.camera.zoom
            Pan = avatar.camera.pan
            Composition = avatar.camera.composition
            Mode = avatar.mode }

    let private renderMode display (capabilities: TerminalCapabilities option) =
        match display, capabilities with
        | AvatarDisplay.Auto, Some caps when caps.KittyGraphics -> AvatarRenderMode.Graphics
        | AvatarDisplay.Auto, Some caps when caps.Sixel -> AvatarRenderMode.Sixel
        | AvatarDisplay.Auto, _
        | AvatarDisplay.Chars, _ -> AvatarRenderMode.Full
        | AvatarDisplay.Braille, _ -> AvatarRenderMode.Braille
        | AvatarDisplay.Kitty, _ -> AvatarRenderMode.Graphics
        | AvatarDisplay.Sixel, _ -> AvatarRenderMode.Sixel

    let private graphicsMode display (capabilities: TerminalCapabilities option) =
        if
            display = AvatarDisplay.Sixel
            || (capabilities |> Option.exists (fun caps -> caps.Sixel && not caps.KittyGraphics))
        then
            AvatarRenderMode.Sixel
        else
            AvatarRenderMode.Graphics

    let createForDisplay display =
        { uiHidden = false
          diagnostics = false
          paused = false
          mode = renderMode display None
          graphicsMode = graphicsMode display None
          camera = cameraFromScene Scene.initial }

    let create (options: AvatarOptions) = createForDisplay options.Display

    let configureDisplay display capabilities =
        AvatarAction.ConfigureGraphics(
            graphicsMode display (Some capabilities),
            if display = AvatarDisplay.Auto then
                Some(renderMode display (Some capabilities))
            else
                None
        )

    let configureGraphics (options: AvatarOptions) capabilities =
        let capabilities = Some capabilities

        let automatic =
            match options.Display with
            | AvatarDisplay.Auto -> Some(renderMode options.Display capabilities)
            | _ -> None

        AvatarAction.ConfigureGraphics(graphicsMode options.Display capabilities, automatic)

    let update action avatar =
        let camera = avatar.camera

        let changeCamera change =
            { avatar with
                camera = applyToScene avatar Scene.initial |> change |> cameraFromScene }

        match action with
        | AvatarAction.ToggleUiOverlay ->
            { avatar with
                uiHidden = not avatar.uiHidden }
        | AvatarAction.SetUiHidden hidden -> { avatar with uiHidden = hidden }
        | AvatarAction.ToggleDiagnostics ->
            { avatar with
                diagnostics = not avatar.diagnostics }
        | AvatarAction.TogglePause ->
            { avatar with
                paused = not avatar.paused }
        | AvatarAction.CycleRenderMode ->
            let mode =
                match avatar.mode with
                | AvatarRenderMode.Full -> AvatarRenderMode.Braille
                | AvatarRenderMode.Braille -> avatar.graphicsMode
                | AvatarRenderMode.Graphics
                | AvatarRenderMode.Sixel -> AvatarRenderMode.Full

            { avatar with mode = mode }
        | AvatarAction.ConfigureGraphics(preferred, automatic) ->
            { avatar with
                graphicsMode = preferred
                mode = defaultArg automatic avatar.mode }
        | AvatarAction.ApplyOptions(previous, next, capabilities) ->
            if next.Display = previous.Display then
                avatar
            else
                { avatar with
                    mode = renderMode next.Display capabilities
                    graphicsMode = graphicsMode next.Display capabilities }
        | AvatarAction.ApplyDisplay(previous, next, capabilities) ->
            if next = previous then
                avatar
            else
                { avatar with
                    mode = renderMode next capabilities
                    graphicsMode = graphicsMode next capabilities }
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
                        pitch = 0.f } }
        | AvatarAction.ResetCamera ->
            { avatar with
                camera = cameraFromScene Scene.initial }
        | AvatarAction.Orbit(yaw, pitch) ->
            let zoom = max 1.f camera.zoom
            changeCamera (CameraInput.orbit (yaw / zoom) (pitch / zoom))
        | AvatarAction.Drag(rows, dx, dy) -> changeCamera (CameraInput.drag rows dx dy)
        | AvatarAction.Zoom notches -> changeCamera (CameraInput.zoom notches)
        | AvatarAction.SetPan pan ->
            { avatar with
                camera = { camera with pan = pan } }
