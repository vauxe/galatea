namespace Galatea.Tui

open System.Numerics
open Galatea.Avatar
open Galatea.Terminal

[<RequireQualifiedAccess>]
type AvatarStage =
    | Split
    | Cinema
    | Full of composerOpen: bool

    member this.mode =
        match this with
        | AvatarStage.Split -> AvatarStageMode.Split
        | AvatarStage.Cinema -> AvatarStageMode.Cinema
        | AvatarStage.Full _ -> AvatarStageMode.Full

[<RequireQualifiedAccess>]
type AvatarAction =
    | CycleStage of fromCanvas: bool
    | OpenComposer
    | ReturnToComposer
    | ToggleDiagnostics
    | TogglePause
    | CycleRenderMode
    | ConfigureGraphics of preferred: AvatarRenderMode * automatic: AvatarRenderMode option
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
    { stage: AvatarStage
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

    let private stageFor =
        function
        | AvatarStageMode.Split -> AvatarStage.Split
        | AvatarStageMode.Cinema -> AvatarStage.Cinema
        | AvatarStageMode.Full -> AvatarStage.Full false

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

    let create (options: AvatarOptions) =
        { stage = stageFor options.Layout
          diagnostics = false
          paused = false
          mode = renderMode options.Display None
          graphicsMode = graphicsMode options.Display None
          camera = cameraFromScene Scene.initial }

    let configureGraphics (options: AvatarOptions) capabilities =
        let capabilities = Some capabilities

        let automatic =
            match options.Display with
            | AvatarDisplay.Auto -> Some(renderMode options.Display capabilities)
            | _ -> None

        AvatarAction.ConfigureGraphics(graphicsMode options.Display capabilities, automatic)

    let setComposer openComposer avatar =
        match avatar.stage with
        | AvatarStage.Full wasOpen when wasOpen <> openComposer ->
            { avatar with
                stage = AvatarStage.Full openComposer }
        | _ -> avatar

    let update action avatar =
        let camera = avatar.camera

        let changeCamera change =
            { avatar with
                camera = applyToScene avatar Scene.initial |> change |> cameraFromScene }

        match action with
        | AvatarAction.CycleStage _ ->
            let stage =
                match avatar.stage with
                | AvatarStage.Split -> AvatarStage.Cinema
                | AvatarStage.Cinema -> AvatarStage.Full false
                | AvatarStage.Full _ -> AvatarStage.Split

            { avatar with stage = stage }
        | AvatarAction.OpenComposer -> setComposer true avatar
        | AvatarAction.ReturnToComposer ->
            match avatar.stage with
            | AvatarStage.Full _ ->
                { avatar with
                    stage = AvatarStage.Split }
            | _ -> avatar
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
            let updated =
                if next.Layout = previous.Layout then
                    avatar
                else
                    { avatar with
                        stage = stageFor next.Layout }

            if next.Display = previous.Display then
                updated
            else
                { updated with
                    mode = renderMode next.Display capabilities
                    graphicsMode = graphicsMode next.Display capabilities }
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
