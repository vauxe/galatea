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

    let private glyphMode (options: AvatarOptions) =
        if options.Glyphs = AvatarGlyphMode.Braille then
            AvatarRenderMode.Braille
        else
            AvatarRenderMode.Full

    let create (options: AvatarOptions) =
        { stage =
            match options.Layout with
            | AvatarStageMode.Split -> AvatarStage.Split
            | AvatarStageMode.Cinema -> AvatarStage.Cinema
            | AvatarStageMode.Full -> AvatarStage.Full false
          diagnostics = false
          paused = false
          mode =
            match options.Graphics with
            | AvatarGraphics.Sixel -> AvatarRenderMode.Sixel
            | AvatarGraphics.Kitty -> AvatarRenderMode.Graphics
            | AvatarGraphics.Auto
            | AvatarGraphics.Off -> glyphMode options
          graphicsMode =
            if options.Graphics = AvatarGraphics.Sixel then
                AvatarRenderMode.Sixel
            else
                AvatarRenderMode.Graphics
          camera = cameraFromScene Scene.initial }

    let configureGraphics (options: AvatarOptions) (capabilities: TerminalCapabilities) =
        let preferred =
            match options.Graphics with
            | AvatarGraphics.Kitty -> AvatarRenderMode.Graphics
            | AvatarGraphics.Sixel -> AvatarRenderMode.Sixel
            | AvatarGraphics.Auto
            | AvatarGraphics.Off ->
                if capabilities.Sixel && not capabilities.KittyGraphics then
                    AvatarRenderMode.Sixel
                else
                    AvatarRenderMode.Graphics

        let automatic =
            if options.Graphics <> AvatarGraphics.Auto then
                None
            elif capabilities.KittyGraphics then
                Some AvatarRenderMode.Graphics
            elif capabilities.Sixel then
                Some AvatarRenderMode.Sixel
            else
                Some(glyphMode options)

        AvatarAction.ConfigureGraphics(preferred, automatic)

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
