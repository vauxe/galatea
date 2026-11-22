module Galatea.App.AvatarTests

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Numerics
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.App.TerminalInteractionTests

/// Decodes a Sixel DCS payload (`ESC P ... q ... ESC \`) into `(width, height, rgb24)` for verification.
let private decodeSixel (payload: string) =
    let clampByte value = byte (Math.Clamp(value, 0, 255))

    if
        not (payload.StartsWith("\u001bP", StringComparison.Ordinal))
        || not (payload.EndsWith("\u001b\\", StringComparison.Ordinal))
    then
        invalidArg "payload" "Sixel payload must start with DCS and end with ST."

    let qIdx = payload.IndexOf('q', StringComparison.Ordinal)

    if qIdx < 2 then
        invalidArg "payload" "Missing Sixel 'q' introducer."

    let endIdx = payload.Length - 2
    let mutable pos = qIdx + 1

    let readInt () =
        let mutable v = 0

        while pos < endIdx && payload[pos] >= '0' && payload[pos] <= '9' do
            v <- v * 10 + (int payload[pos] - int '0')
            pos <- pos + 1

        v

    if pos >= endIdx || payload[pos] <> '"' then
        invalidArg "payload" "Expected Sixel raster attributes."

    pos <- pos + 1
    let _pan = readInt ()

    if pos < endIdx && payload[pos] = ';' then
        pos <- pos + 1

    let _pad = readInt ()

    if pos < endIdx && payload[pos] = ';' then
        pos <- pos + 1

    let width = readInt ()

    if pos < endIdx && payload[pos] = ';' then
        pos <- pos + 1

    let height = readInt ()

    if width <= 0 || height <= 0 || width > 8192 || height > 8192 then
        invalidArg "payload" "Invalid Sixel raster dimensions."

    let rgb = Array.zeroCreate<byte> (width * height * 3)
    let pal = Array.zeroCreate<byte> (256 * 3)
    let mutable curColor = 0
    let mutable x = 0
    let mutable bandY = 0

    let paintColumn (mask: int) (repeatCount: int) =
        let r = pal[curColor * 3]
        let g = pal[curColor * 3 + 1]
        let b = pal[curColor * 3 + 2]

        for _ = 1 to repeatCount do
            if x < width && mask <> 0 then
                for dy = 0 to 5 do
                    if (mask &&& (1 <<< dy)) <> 0 && bandY + dy < height then
                        let idx = ((bandY + dy) * width + x) * 3
                        rgb[idx] <- r
                        rgb[idx + 1] <- g
                        rgb[idx + 2] <- b

            x <- x + 1

    while pos < endIdx do
        match payload[pos] with
        | '#' ->
            pos <- pos + 1
            let reg = Math.Clamp(readInt (), 0, 255)

            if pos < endIdx && payload[pos] = ';' then
                pos <- pos + 1
                let mode = readInt ()

                if pos < endIdx && payload[pos] = ';' then
                    pos <- pos + 1

                let p1 = readInt ()

                if pos < endIdx && payload[pos] = ';' then
                    pos <- pos + 1

                let p2 = readInt ()

                if pos < endIdx && payload[pos] = ';' then
                    pos <- pos + 1

                let p3 = readInt ()

                if mode = 2 then
                    pal[reg * 3] <- clampByte ((p1 * 255 + 50) / 100)
                    pal[reg * 3 + 1] <- clampByte ((p2 * 255 + 50) / 100)
                    pal[reg * 3 + 2] <- clampByte ((p3 * 255 + 50) / 100)

            curColor <- reg
        | '!' ->
            pos <- pos + 1
            let count = max 1 (readInt ())

            if pos < endIdx && payload[pos] >= '?' && payload[pos] <= '~' then
                let mask = int payload[pos] - 63
                pos <- pos + 1
                paintColumn mask count
        | '$' ->
            pos <- pos + 1
            x <- 0
        | '-' ->
            pos <- pos + 1
            x <- 0
            bandY <- bandY + 6
        | ch when ch >= '?' && ch <= '~' ->
            pos <- pos + 1
            paintColumn (int ch - 63) 1
        | _ -> pos <- pos + 1

    struct (width, height, rgb)

let private options =
    { Model = Path.Combine(Path.GetTempPath(), "avatar-test.pmx")
      Motion = None
      Layout = AvatarStageMode.Split
      Display = AvatarDisplay.Chars }

let private model =
    let vertex position =
        { Position = position
          Normal = Vector3.UnitY
          UV = Vector2.Zero
          Bones = [| 0 |]
          Weights = [| 1.f |]
          Sdef = None
          EdgeScale = 1.f }

    { Name = "synthetic"
      SourceSha256 = None
      Vertices = [| vertex (Vector3(-2.f, 1.f, -1.f)); vertex (Vector3(2.f, 11.f, 3.f)) |]
      Indices = [||]
      Textures = [||]
      Materials = [||]
      Bones = [||]
      Morphs = [||]
      RigidBodies = [||]
      Joints = [||]
      Height = 10.f }

let private bone name position parent = Bone.simple name position parent

let private waitFor description condition =
    task {
        let until = DateTime.UtcNow.AddSeconds 5.

        while not (condition ()) do
            if DateTime.UtcNow > until then
                failtest ("Timeout: " + description)

            do! System.Threading.Tasks.Task.Delay(10)

        return ()
    }

let private temporary action =
    task {
        let root =
            Path.Combine(Path.GetTempPath(), "galatea-avatar-test-" + Guid.NewGuid().ToString("N"))

        Directory.CreateDirectory root |> ignore

        try
            return! action root
        finally
            Directory.Delete(root, true)
    }

let private writePmxFixture
    (sharedToons: int list)
    (sdef: Sdef option)
    path
    (ranges: int list)
    (morphEntries: int list)
    (textures: string list)
    =
    use writer = new BinaryWriter(File.Create path)

    let text (value: string) =
        let bytes = Encoding.UTF8.GetBytes value
        writer.Write bytes.Length
        writer.Write bytes

    let floats values =
        values |> List.iter (fun (value: float32) -> writer.Write value)

    writer.Write(Encoding.ASCII.GetBytes "PMX ")
    writer.Write 2.f
    writer.Write 8uy
    writer.Write [| 1uy; 0uy; 4uy; 4uy; 4uy; 4uy; 4uy; 4uy |]
    [ "fixture"; ""; ""; "" ] |> List.iter text
    writer.Write 3

    for x, y in [ -1.f, 0.f; 0.f, 2.f; 1.f, 0.f ] do
        floats [ x; y; 0.f; 0.f; 0.f; -1.f; 0.f; 0.f ]

        match sdef with
        | None ->
            writer.Write 0uy
            writer.Write 0
        | Some control ->
            writer.Write 3uy
            writer.Write 0
            writer.Write 0
            writer.Write 0.6f

            for v in [ control.Center; control.Radius0; control.Radius1 ] do
                floats [ v.X; v.Y; v.Z ]

        writer.Write 1.f

    [ 3; 0; 1; 2 ] |> List.iter writer.Write
    writer.Write textures.Length
    textures |> List.iter text
    writer.Write ranges.Length

    for material, count in List.indexed ranges do
        let textureIndex = min material (textures.Length - 1)
        text "material"
        text ""
        floats [ 1.f; 1.f; 1.f; 1.f; 0.f; 0.f; 0.f; 0.f; 0.f; 0.f; 0.f ]
        writer.Write 1uy // Double-sided.
        floats [ 0.f; 0.f; 0.f; 1.f; 1.f ]
        writer.Write textureIndex
        writer.Write -1
        writer.Write 0uy

        match List.tryItem material sharedToons with
        | Some slot ->
            writer.Write 1uy
            writer.Write(byte slot)
        | None ->
            writer.Write 0uy
            writer.Write textureIndex // Share albedo and Toon.

        text ""
        writer.Write count

    writer.Write 1
    text "root"
    text ""
    floats [ 0.f; 0.f; 0.f ]
    writer.Write -1
    writer.Write 0
    writer.Write 0us
    floats [ 0.f; 0.f; 0.f ]
    writer.Write morphEntries.Length

    for count in morphEntries do
        text "group"
        text ""
        writer.Write 0uy
        writer.Write 0uy
        writer.Write count
        writer.BaseStream.Seek(int64 count * 8L, SeekOrigin.Current) |> ignore

    writer.Write 0 // Display frames; also completes sparse Morph data.

let private writePmxWithSdef = writePmxFixture []

let private writePmx path ranges morphs texture =
    writePmxWithSdef None path ranges morphs (Option.toList texture)

let private writeTransparentTga path =
    let header = Array.zeroCreate<byte> 18
    header[2] <- 2uy
    header[12] <- 1uy
    header[14] <- 1uy
    header[16] <- 32uy
    header[17] <- 8uy
    File.WriteAllBytes(path, Array.append header [| 30uy; 20uy; 10uy; 128uy |])

let private writeTwoPixelBmp (path: string) =
    use writer = new BinaryWriter(File.Create path)
    writer.Write([| byte 'B'; byte 'M' |])
    writer.Write 62
    writer.Write 0
    writer.Write 54
    writer.Write 40
    writer.Write 2
    writer.Write 1
    writer.Write 1s
    writer.Write 24s

    for value in [ 0; 8; 0; 0; 0; 0 ] do
        writer.Write value

    writer.Write([| 0uy; 0uy; 255uy; 255uy; 0uy; 0uy; 0uy; 0uy |])

type private FakeRenderer(?fail: bool, ?disposeFailure: string) =
    let mutable disposed = false
    let mutable speaking = false
    let mutable count = 0
    let gate = obj ()
    let sixelEncoder = SixelCodec.Encoder()
    let mutable lastRequest: FrameRequest option = None
    member _.Disposed = Volatile.Read(&disposed)
    member _.Speaking = Volatile.Read(&speaking)
    member _.Count = Volatile.Read(&count)
    member _.Request = lock gate (fun () -> lastRequest.Value)

    interface IAvatarRenderer with
        member _.Description = "Synthetic GPU"
        member _.ModelHeight = 10.f

        member _.Render(request, _) =
            if defaultArg fail false then
                invalidOp "synthetic GPU failure"

            Volatile.Write(&speaking, request.State.SpeakingUntil > request.State.Time)
            lock gate (fun () -> lastRequest <- Some request)
            Interlocked.Increment(&count) |> ignore

            let frame =
                if request.State.Mode = AvatarRenderMode.Graphics then
                    let png =
                        Convert.ToBase64String([| 137uy; 80uy; 78uy; 71uy; 13uy; 10uy; 26uy; 10uy |])

                    new CellFrame(request.Columns, request.Rows, png, graphicsFormat = GraphicsFormat.KittyPng)
                elif request.State.Mode = AvatarRenderMode.Sixel then
                    let srcW, srcH =
                        GpuRaster.graphicsOutputSize
                            request.Columns
                            request.Rows
                            request.CellPixelWidth
                            request.CellPixelHeight

                    let samples = Array.create (srcW * srcH * 2) 0x00c8e063u

                    let struct (utf8Buf, utf8Len) =
                        lock gate (fun () -> sixelEncoder.EncodeUtf8 srcW srcH samples)

                    new CellFrame(
                        request.Columns,
                        request.Rows,
                        pooledPngBase64Utf8 = utf8Buf,
                        pooledPngBase64Utf8Length = utf8Len,
                        graphicsFormat = GraphicsFormat.SixelDcs
                    )
                else
                    new CellFrame(request.Columns, request.Rows)

            let data = frame.Buffer

            let glyph =
                if request.State.Mode = AvatarRenderMode.Braille then
                    0x28ffu
                else
                    uint32 'A'

            for i in 0 .. request.Columns * request.Rows - 1 do
                data[i * 5] <- glyph
                data[i * 5 + 1] <- 0xffffffu
                data[i * 5 + 2] <- 0u
                data[i * 5 + 3] <- if i % request.Columns < 10 then 0u else 1u

                data[i * 5 + 4] <-
                    BitConverter.SingleToUInt32Bits(if i / request.Columns < request.Rows / 2 then 9.f else 3.f)

            frame

        member _.Pan(_, _, dx, dy, state) =
            { state with
                Pan = state.Pan + Vector3(float32 dx, float32 dy, 0.f) }

        member _.Dispose() =
            Volatile.Write(&disposed, true)
            disposeFailure |> Option.iter invalidOp

let private withClientTerminalFull kitty sixel cellPixels attach preferences enabled fail check =
    task {
        return!
            temporary (fun root ->
                task {
                    let path = Path.Combine(root, "tui.json")

                    let resolvedAvatar =
                        if enabled then
                            Some(defaultArg preferences.avatar options)
                        else
                            None

                    ClientPresentationFixture.writePreferences
                        path
                        { preferences with
                            avatar = resolvedAvatar }
                    |> Result.defaultWith failtest

                    let device =
                        TestTerminalDevice(100, 45, ?kitty = kitty, ?sixel = sixel, ?cellPixels = cellPixels)

                    use renderer = new FakeRenderer(fail = fail)
                    let mutable created = 0

                    let factory config invalidate =
                        created <- created + 1
                        new AvatarView(config, renderer, invalidate)

                    use peer = new ClientConnectionFixture()
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 15.)

                    let running =
                        TerminalClient.runWithAvatar
                            factory
                            device
                            attach
                            (fun _ -> Ok())
                            (Some path)
                            root
                            "main"
                            peer.Connection
                            cancellation.Token

                    do!
                        (Galatea.TestSupport.withAsyncCleanup
                            (fun () ->
                                task {
                                    do! waitFor "client composer" (fun () -> device.Contains "Message Galatea")

                                    return! check device peer renderer (fun () -> created) cancellation.Token
                                })
                            (fun () ->
                                task {
                                    cancellation.Cancel()
                                    return! running.WaitAsync(TimeSpan.FromSeconds 5.)
                                }))

                    if enabled then
                        return Expect.isTrue renderer.Disposed "worker joined before renderer disposal"
                })

    }

let private withClientTerminal sixel cellPixels attach preferences enabled fail check =
    task { return! withClientTerminalFull None sixel cellPixels attach preferences enabled fail check }

let private withClientAttached attach preferences enabled fail check =
    task { return! withClientTerminal None None attach preferences enabled fail check }

let private withClientPreferences preferences enabled fail check =
    task { return! withClientAttached ignore preferences enabled fail check }

let private withClient enabled fail check =
    task { return! withClientPreferences ClientPreferences.defaults enabled fail check }

let tests =
    testList
        "avatar"
        [ testList
              "unit"
              [ testCase "stage drag uses the canvas height with or without a footer"
                <| fun () ->
                    use renderer = new FakeRenderer()
                    use view = new AvatarView(options, renderer, ignore)

                    let focus =
                        { new IFocusControl with
                            member _.FocusNext() = ()
                            member _.FocusPrevious() = ()
                            member _.FocusVertical _ = ()
                            member _.FocusHorizontal _ = ()
                            member _.Focus _ = () }

                    for width, height, canvasHeight in [ 40, 12, 11; 24, 6, 6 ] do
                        let actions = ResizeArray<ClientAction>()

                        let stage =
                            view.RenderStage(
                                width,
                                height,
                                AvatarInteraction.create options,
                                actions.Add,
                                ignore,
                                ignore
                            )

                        let bounds =
                            { Rect.Empty with
                                Width = width
                                Height = height }

                        let bindings = Bindings(focus, bounds)
                        stage.Configure |> List.iter (fun configure -> configure bindings)

                        let start =
                            { Column = 5
                              Row = 3
                              LocalColumn = 5
                              LocalRow = 3
                              Bounds = bounds
                              Button = MouseButton.Left
                              Modifiers = Modifiers.None
                              ClickCount = 1 }

                        let next =
                            { start with
                                Column = 7
                                Row = 6
                                LocalColumn = 7
                                LocalRow = 6 }

                        (bindings.Drag.Value start).Value.Move next
                        (bindings.RightDrag.Value start).Value.Move next

                        Expect.sequenceEqual
                            actions
                            [ ClientAction.Avatar(AvatarAction.Drag(canvasHeight, 2, 3))
                              ClientAction.PanAvatar(width, canvasHeight, 2, 3) ]
                            "orbit and pan use the drawable rows"

                testCase "the Full stage composer follows draft transitions without a renderer"
                <| fun () ->
                    let apply action state =
                        ClientTransition.update (ClientEvent.Act action) state

                    let stage state =
                        state.interaction.avatar |> Option.map _.stage

                    let initial, _ =
                        ClientState.create (Path.GetTempPath()) "main"
                        |> apply (
                            ClientAction.EnableAvatar
                                { options with
                                    Layout = AvatarStageMode.Full }
                        )

                    Expect.equal
                        (ClientComposer.avatarLayout 136 38 initial)
                        AvatarLayout.FullStage
                        "Full starts immersive"

                    let openComposer, _ = apply (ClientAction.Avatar AvatarAction.OpenComposer) initial

                    Expect.equal
                        (stage openComposer)
                        (Some(AvatarStage.Full true))
                        "stage input opens the empty composer"

                    let dismissed, effects = apply ClientAction.ComposerDismiss openComposer
                    Expect.equal (stage dismissed) (Some(AvatarStage.Full false)) "Esc closes only the composer"
                    Expect.isEmpty effects "empty dismissal does not interrupt the agent"

                    let editing, _ = apply (ClientAction.InsertComposerText "hello") dismissed
                    Expect.equal (stage editing) (Some(AvatarStage.Full true)) "typing opens Full mode's composer"

                    let exiting, _ = apply (ClientAction.SetExiting true) editing
                    let refused, effects = apply ClientAction.ComposerEnter exiting
                    Expect.isEmpty effects "exit blocks submission"
                    Expect.equal (stage refused) (Some(AvatarStage.Full true)) "refusal keeps the composer open"
                    Expect.equal (ClientState.composerEditor refused).Text "hello" "refusal retains the draft"

                    let sent, effects = apply ClientAction.ComposerEnter editing

                    let messages =
                        effects
                        |> List.choose (function
                            | ClientEffect.Send(Request.Message message) -> Some message.text
                            | _ -> None)

                    Expect.equal messages [ "hello" ] "submit sends the draft once"
                    Expect.equal (stage sent) (Some(AvatarStage.Full false)) "acceptance collapses the composer"

                    let returned, _ = apply (ClientAction.Avatar AvatarAction.ReturnToComposer) sent
                    Expect.equal (stage returned) (Some AvatarStage.Split) "Esc on the stage returns to Split"

                    Expect.equal
                        (stage openComposer)
                        (Some(AvatarStage.Full true))
                        "later actions preserve older snapshots"

                testCase "entering Full with an existing draft keeps chat visible until the draft is cleared"
                <| fun () ->
                    let apply action state =
                        ClientTransition.update (ClientEvent.Act action) state |> fst

                    let full =
                        ClientState.create (Path.GetTempPath()) "main"
                        |> apply (
                            ClientAction.EnableAvatar
                                { options with
                                    Layout = AvatarStageMode.Cinema }
                        )
                        |> apply (ClientAction.InsertComposerText "unsent draft")
                        |> apply (ClientAction.Avatar(AvatarAction.CycleStage false))

                    Expect.equal
                        (ClientState.composerEditor full).Text
                        "unsent draft"
                        "the layout switch preserves the draft"

                    Expect.equal
                        (ClientComposer.avatarLayout 136 38 full)
                        (AvatarLayout.TopCameo 26)
                        "the existing draft keeps chat on screen"

                    let cleared = apply ClientAction.HandleInterrupt full

                    Expect.equal (ClientState.composerEditor cleared).Text "" "Ctrl+C clears the idle draft"

                    Expect.equal
                        (ClientComposer.avatarLayout 136 38 cleared)
                        AvatarLayout.FullStage
                        "clearing restores Full"

                testCase "avatar commands change snapshot diagnostics and camera state"
                <| fun () ->
                    let apply action state =
                        ClientTransition.update (ClientEvent.Act action) state

                    let avatar (state: ClientSnapshot) = state.interaction.avatar |> Option.get

                    let initial, _ =
                        ClientState.create (Path.GetTempPath()) "main"
                        |> apply (ClientAction.EnableAvatar options)

                    let changed, _ = apply (ClientAction.Avatar(AvatarAction.Orbit(0.2f, 0.1f))) initial

                    let diagnostics, _ =
                        changed
                        |> apply ClientAction.OpenOmniPalette
                        |> fst
                        |> apply (ClientAction.SetOmniEditor(TextEditor "Avatar: Diagnostics"))
                        |> fst
                        |> apply (ClientAction.AcceptOmni None)

                    Expect.isTrue
                        (avatar diagnostics).diagnostics
                        "the accepted command commits the diagnostics setting"

                    Expect.notEqual
                        (avatar diagnostics).camera
                        (avatar initial).camera
                        "orbit updates the stored camera"

                    let reset, effects =
                        diagnostics
                        |> apply (ClientAction.SetEditor(EditorKey.Message "main", TextEditor("/Avatar: Reset camera")))
                        |> fst
                        |> apply ClientAction.ComposerEnter

                    Expect.equal (avatar reset).camera (avatar initial).camera "slash reset restores the default camera"
                    Expect.isEmpty effects "camera reset requires no renderer effect"

                testCase "SDEF preserves joint volume and rigid endpoint transforms"
                <| fun () ->
                    let vertex =
                        { model.Vertices[0] with
                            Position = Vector3.UnitX
                            Normal = Vector3.UnitY
                            Bones = [| 0; 1 |]
                            Weights = [| 0.5f; 0.5f |]
                            Sdef =
                                Some
                                    { Center = Vector3.Zero
                                      Radius0 = Vector3.Zero
                                      Radius1 = Vector3.Zero } }

                    let matrices =
                        [| Matrix4x4.CreateRotationZ(MathF.PI / 3.f)
                           Matrix4x4.CreateRotationZ(-MathF.PI / 3.f) |]

                    let skinning = Skinning.Evaluator(matrices)
                    let p = skinning.Position(vertex, vertex.Position)
                    Expect.isTrue (Vector3.Distance(p, Vector3.UnitX) < 0.00001f) "spherical twist retains radius"

                    let linear = skinning.Position({ vertex with Sdef = None }, vertex.Position)

                    Expect.isTrue (abs (linear.Length() - 0.5f) < 0.00001f) "linear fixture exhibits the volume loss"

                    for weight in [ 0.f; 1.f ] do
                        let v =
                            { vertex with
                                Weights = [| weight; 1.f - weight |] }

                        let actual = skinning.Position(v, v.Position)

                        let expected =
                            Vector3.Transform(v.Position, matrices[if weight = 1.f then 0 else 1])

                        Expect.isTrue
                            (Vector3.Distance(actual, expected) < 0.00001f)
                            "endpoint selects one rigid transform"

                    let offset =
                        { vertex with
                            Sdef =
                                Some
                                    { Center = Vector3(1.f, 2.f, 3.f)
                                      Radius0 = Vector3(2.f, 1.f, 4.f)
                                      Radius1 = Vector3(-1.f, 4.f, 2.f) } }

                    let transform =
                        Matrix4x4.CreateRotationY(0.8f) * Matrix4x4.CreateTranslation(3.f, 2.f, 1.f)

                    let actual =
                        Skinning.Evaluator([| transform; transform |]).Position(offset, offset.Position)

                    Expect.isTrue
                        (Vector3.Distance(actual, Vector3.Transform(offset.Position, transform)) < 0.00001f)
                        "equal transforms preserve the authored control points"

                    Expect.throws
                        (fun () -> Skinning.rotation (Matrix4x4.CreateScale 2.f) |> ignore)
                        "scaled SDEF transforms are explicit failures"
                testCase "options accept only absolute model and motion paths and defined layout and display values"
                <| fun () ->
                    let root = Path.GetTempPath()

                    for model in [ "relative.pmx"; Path.Combine(root, "model.pmd"); "" ] do
                        Expect.isError (AvatarOptions.tryValidate { options with Model = model }) "invalid model path"

                    for motion in [ "relative.vmd"; Path.Combine(root, "motion.txt") ] do
                        Expect.isError
                            (AvatarOptions.tryValidate { options with Motion = Some motion })
                            "invalid motion path"

                    for json in
                        [ """{"model":"x","model":"y"}"""
                          """{"unexpected":1}"""
                          JsonSerializer.Serialize
                              {| model = options.Model
                                 poses = "ignored" |}
                          JsonSerializer.Serialize
                              {| model = options.Model
                                 display = "window" |}
                          JsonSerializer.Serialize
                              {| model = options.Model
                                 display = true |}
                          JsonSerializer.Serialize
                              {| model = options.Model
                                 layout = "wide" |}
                          JsonSerializer.Serialize
                              {| model = options.Model
                                 lighting = "authored" |}
                          "[]" ] do
                        use document = JsonDocument.Parse json
                        Expect.isError (AvatarOptions.tryParse document.RootElement) "strict avatar options"

                    let defaultOptions =
                        { options with
                            Display = AvatarDisplay.Auto }

                    let minimal = JsonSerializer.SerializeToElement {| model = options.Model |}
                    Expect.equal (AvatarOptions.parse minimal) (Some defaultOptions) "omitted fields use defaults"

                    for display, key in
                        [ AvatarDisplay.Auto, "auto"
                          AvatarDisplay.Chars, "chars"
                          AvatarDisplay.Braille, "braille"
                          AvatarDisplay.Kitty, "kitty"
                          AvatarDisplay.Sixel, "sixel" ] do
                        let configured = { options with Display = display }
                        let json = AvatarOptions.toJson (Some configured)

                        if display = AvatarDisplay.Auto then
                            Expect.isFalse (json.TryGetProperty("display") |> fst) "default auto is omitted"
                        else
                            Expect.equal (json.GetProperty("display").GetString()) key "lowercase wire value"

                        Expect.equal (AvatarOptions.parse json) (Some configured) "display round-trips"

                        let upper =
                            JsonSerializer.SerializeToElement
                                {| model = options.Model
                                   display = key.ToUpperInvariant() |}

                        Expect.equal (AvatarOptions.parse upper) (Some configured) "display accepts uppercase"

                    for layout, key in [ AvatarStageMode.Cinema, "cinema"; AvatarStageMode.Full, "full" ] do
                        let configured = { options with Layout = layout }
                        let json = AvatarOptions.toJson (Some configured)
                        Expect.equal (json.GetProperty("layout").GetString()) key "layout wire value"
                        Expect.equal (AvatarOptions.parse json) (Some configured) "layout round-trips"

                testCase "display resolves explicit modes and auto capabilities with a sensible stage cycle"
                <| fun () ->
                    let resolve display kitty sixel =
                        let opts = { options with Display = display }

                        let caps =
                            { TerminalCapabilities.Unknown with
                                KittyGraphics = kitty
                                Sixel = sixel }

                        AvatarInteraction.create opts
                        |> AvatarInteraction.update (AvatarInteraction.configureGraphics opts caps)

                    for kitty, sixel, expected in
                        [ true, false, AvatarRenderMode.Graphics
                          true, true, AvatarRenderMode.Graphics
                          false, true, AvatarRenderMode.Sixel
                          false, false, AvatarRenderMode.Full ] do
                        Expect.equal (resolve AvatarDisplay.Auto kitty sixel).mode expected "auto render mode"

                        for display, mode in
                            [ AvatarDisplay.Chars, AvatarRenderMode.Full
                              AvatarDisplay.Braille, AvatarRenderMode.Braille
                              AvatarDisplay.Kitty, AvatarRenderMode.Graphics
                              AvatarDisplay.Sixel, AvatarRenderMode.Sixel ] do
                            let live = resolve display kitty sixel
                            Expect.equal live.mode mode "explicit display takes precedence"

                            let preferred =
                                if display = AvatarDisplay.Sixel || (sixel && not kitty) then
                                    AvatarRenderMode.Sixel
                                else
                                    AvatarRenderMode.Graphics

                            let cycled =
                                AvatarInteraction.update
                                    AvatarAction.CycleRenderMode
                                    { live with
                                        mode = AvatarRenderMode.Braille }

                            Expect.equal cycled.mode preferred "stage cycle uses the preferred graphics protocol"
                testCase "texture budget admits the exact total and rejects additional maps"
                <| fun () ->
                    let budget = TextureBudget()
                    budget.Reserve 134217728L
                    budget.Reserve 134217728L
                    Expect.throwsT<InvalidOperationException> (fun () -> budget.Reserve 1L) "combined pixel budget"
                    Expect.throwsT<InvalidOperationException> (fun () -> budget.Reserve -1L) "negative allocation"
                    budget.Reserve 0L
                testCaseTask "PMX texture aliases share one albedo image and one budgeted opaque image"
                <| fun () ->
                    temporary (fun root ->
                        task {
                            writeTransparentTga (Path.Combine(root, "transparent.tga"))
                            let path = Path.Combine(root, "aliases.pmx")

                            writePmxWithSdef
                                None
                                path
                                [ 3; 0; 0 ]
                                []
                                [ "transparent.tga"; "./transparent.tga"; "transparent.tga" ]

                            let model = Model.load path
                            Expect.equal model.Textures.Length 2 "three slots retain only the two alpha variants"
                            let albedo = model.Materials[0].Texture
                            let toon = model.Materials[0].ToonTexture

                            for material in model.Materials do
                                Expect.equal material.Texture albedo "albedo aliases share an index"
                                Expect.equal material.ToonTexture toon "Toon aliases share the opaque index"

                            Expect.equal model.Textures[albedo].Pixels[0].A 128uy "albedo alpha is preserved"
                            Expect.equal model.Textures[toon].Pixels[0].A 255uy "Toon alpha is opaque"

                            let budget = Model.textureBudget model
                            budget.Reserve(268435456L - 2L)

                            Expect.throwsT<InvalidOperationException>
                                (fun () -> budget.Reserve 1L)
                                "both images count once"
                        })
                testCase "GPU completion observes readiness cancellation failure and timeout"
                <| fun () ->
                    let timeout = TimeSpan.FromSeconds 1.
                    let mutable polls = 0

                    GpuCompletion.wait
                        (fun () ->
                            polls <- polls + 1
                            polls = 3)
                        CancellationToken.None
                        timeout

                    Expect.equal polls 3 "pending readback eventually completes"
                    use cancelled = new CancellationTokenSource()

                    Expect.throwsT<OperationCanceledException>
                        (fun () ->
                            GpuCompletion.wait
                                (fun () ->
                                    cancelled.Cancel()
                                    false)
                                cancelled.Token
                                timeout)
                        "cancellation interrupts pending completion"

                    Expect.throwsT<InvalidOperationException>
                        (fun () ->
                            GpuCompletion.wait (fun () -> invalidOp "device lost") CancellationToken.None timeout)
                        "device failures propagate"

                    Expect.throwsT<TimeoutException>
                        (fun () ->
                            GpuCompletion.wait (fun () -> false) CancellationToken.None (TimeSpan.FromMilliseconds 10.))
                        "pending readback is bounded"
                testCase "portrait anchor uses rest head or translated mesh bounds"
                <| fun () ->
                    let position = Vector3(0.f, 8.f, 1.f)

                    let headed =
                        { model with
                            Bones = [| bone "頭" position -1 |] }

                    Expect.equal (Camera.faceAnchor headed) position "rest head needs no named material"

                    let fallback = Camera.faceAnchor model
                    Expect.isLessThan (Vector3.Distance(fallback, Vector3(0.f, 9.85f, 1.f))) 0.0001f "upper mesh target"

                    let offset = Vector3(7.f, -3.f, 5.f)

                    for source in [ model; headed ] do
                        let shifted =
                            { source with
                                Vertices =
                                    source.Vertices
                                    |> Array.map (fun v ->
                                        { v with
                                            Position = v.Position + offset })
                                Bones =
                                    source.Bones
                                    |> Array.map (fun b ->
                                        { b with
                                            Position = b.Position + offset }) }

                        Expect.isLessThan
                            (Vector3.Distance(Camera.faceAnchor shifted, Camera.faceAnchor source + offset))
                            0.0001f
                            "framing follows translated geometry"
                testCase "secondary motion preserves constraints, deterministic steps and reset boundaries"
                <| fun () ->
                    let source =
                        { model with
                            Bones = [| bone "root" Vector3.Zero -1; bone "spring" Vector3.Zero 0 |] }

                    let spring: SecondaryMotion.Spring =
                        { Bone = 1
                          Tip = Vector3.UnitX
                          Stiffness = 4.f
                          Damping = 3.f
                          Gravity = Vector3(0.f, -2.f, 0.f)
                          Radius = 0.04f
                          MaxAngle = 0.6f }

                    let profile: SecondaryMotion.Profile =
                        { Springs = [| spring |]
                          Colliders = [||]
                          ExplicitJson = false }

                    let create () =
                        Animator.Evaluator(source, motion = profile)

                    let sample (e: Animator.Evaluator) time =
                        let pose = e.Evaluate { Scene.initial with Time = time }
                        Vector3.Transform(Vector3.UnitX, pose.Matrices[1])

                    let run rate =
                        let e = create ()

                        for i in 0 .. rate * 2 do
                            sample e (float i / float rate) |> ignore

                        sample e 2.

                    let a, b = run 30, run 60
                    Expect.isLessThan (Vector3.Distance(a, b)) 0.00001f "fixed ticks agree across frame rates"
                    Expect.isLessThan a.Y -0.05f "gravity visibly deflects the spring"
                    Expect.isLessThan (abs (a.Length() - 1.f)) 0.00001f "bone length stays fixed"
                    Expect.isGreaterThanOrEqual a.X (cos 0.6f - 0.00001f) "angular excursion stays bounded"
                    let e = create ()
                    let rest = sample e 0.

                    for i in 1..240 do
                        sample e (float i / 120.) |> ignore

                    let paused = sample e 2.
                    Expect.equal (sample e 2.) paused "repeated time does not advance simulation"
                    Expect.equal (sample e 20.) rest "long gap resets instead of unbounded catch-up"
                    Expect.equal (sample e 0.) rest "rewind resets history"
                    e.Reset()
                    Expect.equal (sample e 2.) rest "explicit reset clears motion history"
                    Expect.throws (fun () -> sample e Double.NaN |> ignore) "nonfinite time fails"
                testCase "secondary motion projects feasible capsule collisions without stretching"
                <| fun () ->
                    let source =
                        { model with
                            Bones = [| bone "root" Vector3.Zero -1; bone "spring" Vector3.Zero 0 |] }

                    let center = Vector3(0.95f, -0.35f, 0.f)

                    let profile: SecondaryMotion.Profile =
                        { Springs =
                            [| { Bone = 1
                                 Tip = Vector3.UnitX
                                 Stiffness = 4.f
                                 Damping = 5.f
                                 Gravity = Vector3(0.f, -2.f, 0.f)
                                 Radius = 0.04f
                                 MaxAngle = 0.8f } |]
                          Colliders =
                            [| { Bone = 0
                                 Start = center
                                 End = center
                                 Radius = 0.15f } |]
                          ExplicitJson = false }

                    let e = Animator.Evaluator(source, motion = profile)

                    for i in 0..600 do
                        let pose =
                            e.Evaluate
                                { Scene.initial with
                                    Time = float i / 120. }

                        let point = Vector3.Transform(Vector3.UnitX, pose.Matrices[1])

                        Expect.isGreaterThanOrEqual
                            (Vector3.Distance(point, center))
                            0.189f
                            "tip remains outside capsule"

                        Expect.isLessThan (abs (point.Length() - 1.f)) 0.0001f "collision preserves link length"
                testCaseTask "secondary motion profiles bind exact bones and reject ambiguous controls"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let digest = String.replicate 64 "A"

                                    let source =
                                        { model with
                                            SourceSha256 = Some digest
                                            Bones = [| bone "root" Vector3.Zero -1; bone "spring" Vector3.Zero 0 |] }

                                    let path = Path.Combine(root, "motion.json")

                                    let json =
                                        JsonSerializer.Serialize
                                            {| modelSha256 = digest
                                               springs =
                                                [| {| bone = 1
                                                      name = "spring"
                                                      tip = [| 1.f; 0.f; 0.f |]
                                                      stiffness = 10.f
                                                      damping = 5.f
                                                      gravity = [| 0.f; -1.f; 0.f |]
                                                      radius = 0.1f
                                                      maxAngle = 0.5f |} |]
                                               colliders = ([||]: obj array) |}

                                    File.WriteAllText(path, json)
                                    let profile = SecondaryMotion.load source path
                                    Expect.equal profile.Springs[0].Bone 1 "explicit index is retained"

                                    for bad in
                                        [ json.Replace(digest, String.replicate 64 "B")
                                          json.Replace("\"spring\"", "\"wrong\"")
                                          "{\"version\":1," + json.Substring(1)
                                          json.Replace("\"colliders\":[]", "\"colliders\":[],\"colliders\":[]")
                                          json.Replace("\"stiffness\":10", "\"stiffness\":-1")
                                          json.Replace("\"radius\":0.1", "\"radius\":0.1,\"unknown\":0") ] do
                                        File.WriteAllText(path, bad)

                                        Expect.throws
                                            (fun () -> SecondaryMotion.load source path |> ignore)
                                            "invalid profile fails"

                                    Expect.throws
                                        (fun () ->
                                            SecondaryMotion.validate
                                                source
                                                { profile with
                                                    Springs = Array.create 2 profile.Springs[0] }
                                            |> ignore)
                                        "duplicate spring rejected"

                                    let withCollider =
                                        { profile with
                                            Colliders =
                                                [| { Bone = 1
                                                     Start = Vector3.Zero
                                                     End = Vector3.UnitX
                                                     Radius = 0.1f } |] }

                                    Expect.isTrue withCollider.ExplicitJson "record copies preserve the profile source"

                                    Expect.throws
                                        (fun () -> SecondaryMotion.validate source withCollider |> ignore)
                                        "dynamic collider feedback rejected"

                                    let motionOptions = { options with Motion = Some path }

                                    return
                                        Expect.equal
                                            (AvatarOptions.toJson (Some motionOptions) |> AvatarOptions.parse)
                                            (Some motionOptions)
                                            "motion path survives worker serialization"
                                })

                    }
                testCase "speech owns vowel shapes and blinks suppress competing eyelid expressions"
                <| fun () ->
                    let source =
                        { model with
                            Bones = [| bone "root" Vector3.Zero -1 |]
                            Morphs =
                                [| for name in [ "まばたき"; "びっくり"; "なごみ"; "お"; "ω"; "あ" ] -> Morph.vertex name [||] |] }

                    let e = Animator.Evaluator source

                    for expression, mouth, eye in [ Expression.Surprise, 3, 1; Expression.Shy, 4, 2 ] do
                        let state =
                            { Scene.initial with
                                Time = 4.56
                                SpeakingUntil = 10.
                                Expression = expression }

                        let talking = (e.Evaluate state).MorphWeights |> Array.copy
                        Expect.equal talking[mouth] 0.f "speech replaces emotional vowel"
                        Expect.isGreaterThan talking[5] 0.f "speech vowel remains active"
                        Expect.isGreaterThan talking[0] 0.99f "blink closes eyelid"
                        Expect.isLessThan talking[eye] 0.0001f "eyelid expressions yield to blink"

                        let silent =
                            (e.Evaluate
                                { state with
                                    Time = 1.
                                    SpeakingUntil = 0. })
                                .MorphWeights

                        Expect.isGreaterThan silent[mouth] 0.f "expression vowel returns outside speech"
                        Expect.isGreaterThan silent[eye] 0.f "expression returns outside blink"
                testCase "unbound bones keep rest rotations while standard mouth binding animates"
                <| fun () ->
                    let source =
                        { model with
                            Bones =
                                [| bone "root" Vector3.Zero -1
                                   bone "ツインテ" Vector3.UnitY 0
                                   bone "右人指１" Vector3.One 0 |]
                            Morphs = [| Morph.vertex "あ" [||]; Morph.vertex "custom" [||] |] }

                    let animator = Animator.Evaluator source

                    for time in [ 0.; 1.; 2. ] do
                        let pose =
                            animator.Evaluate
                                { Scene.initial with
                                    Time = time
                                    SpeakingUntil = 10. }

                        Expect.allEqual pose.Matrices Matrix4x4.Identity "no name-based hair or finger rotations"
                        Expect.isGreaterThan pose.MorphWeights[0] 0.f "standard mouth remains active"
                        Expect.equal pose.MorphWeights[1] 0.f "unknown expression remains inactive"
                testCase "latest frame replacement releases abandoned ownership"
                <| fun () ->
                    use slot = new LatestFrame<CellFrame>()
                    let first = new CellFrame(1, 1)
                    let second = new CellFrame(1, 1)
                    Expect.isTrue (slot.Publish first) "first arrival wakes UI"
                    Expect.isFalse (slot.Publish second) "replacement coalesces notification"

                    Expect.throwsT<ObjectDisposedException>
                        (fun () -> first.Buffer |> ignore)
                        "replaced pool buffer released"

                    use selected = slot.Take().Value
                    Expect.isTrue (obj.ReferenceEquals(selected, second)) "latest ownership transferred"
                testCaseTask "disposing the frame coordinator preserves an already reported fault"
                <| fun () ->
                    task {
                        let failed =
                            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                        let problem = IOException "Render failed."

                        let capture () =
                            { State = Scene.initial
                              Columns = 80
                              Rows = 20
                              CellPixelWidth = 8
                              CellPixelHeight = 16
                              Animating = false
                              InputChangedAt = 0L }

                        use coordinator =
                            new FrameCoordinator(capture, (fun _ _ -> raise problem), ignore, failed.SetResult, 60.)

                        coordinator.Start()
                        do! failed.Task.WaitAsync(TimeSpan.FromSeconds 2.)
                        Expect.equal coordinator.Failure (Some(problem :> exn)) "the original error reaches the client"
                        (coordinator :> IDisposable).Dispose()
                    }
                testCase "frame acceptance rejects obsolete discrete intent and frozen time"
                <| fun () ->
                    let request =
                        { State = Scene.initial
                          Columns = 80
                          Rows = 20
                          CellPixelWidth = 8
                          CellPixelHeight = 16
                          Animating = false
                          InputChangedAt = 0L }

                    Expect.isFalse (FrameAcceptance.accepts request { request with Columns = 81 }) "resize"
                    Expect.isFalse (FrameAcceptance.accepts request { request with CellPixelWidth = 10 }) "cell pixels"

                    Expect.isFalse
                        (FrameAcceptance.accepts
                            request
                            { request with
                                State = { Scene.initial with Time = 1. } })
                        "frozen time"

                    Expect.isFalse
                        (FrameAcceptance.accepts
                            request
                            { request with
                                State =
                                    { Scene.initial with
                                        Expression = Expression.Happy } })
                        "expression"

                    Expect.isTrue
                        (FrameAcceptance.accepts
                            request
                            { request with
                                State = { Scene.initial with Yaw = 0.2f } })
                        "continuous camera may lead"
                testCase "small windows reserve no avatar rows"
                <| fun () ->
                    Expect.equal (AvatarView.Height(80, 24, 12)) 0 "composer retains space"
                    Expect.equal (AvatarView.Height(80, 25, 12)) 13 "minimum stage height"
                    Expect.equal (AvatarView.Height(160, 60, 12)) 48 "remaining stage height"
                    Expect.equal (AvatarView.Height(40, 60, 12)) 0 "minimum render width"
                    Expect.equal (AvatarView.Height(100, 45, 15)) 30 "multiline composer retains space"
                    Expect.equal (AvatarView.Height(80, 27, 15)) 0 "hide before shrinking the composer"
                testCase "group morphs bone morphs translation grants and bounded CCD IK evaluate deterministically"
                <| fun () ->
                    let ikChain =
                        { Target = 2
                          LoopCount = 40
                          LimitAngle = 0.5f
                          Links =
                            [| { Bone = 1
                                 HasLimits = true
                                 MinimumAngle = Vector3(-2.2f, 0.f, 0.f)
                                 MaximumAngle = Vector3(0.f, 0.f, 0.f) }
                               { Bone = 0
                                 HasLimits = false
                                 MinimumAngle = Vector3.Zero
                                 MaximumAngle = Vector3.Zero } |] }

                    let bones =
                        [| Bone.simple "hip" Vector3.Zero -1
                           Bone.simple "knee" (Vector3(0.f, 1.f, 0.f)) 0
                           Bone.simple "ankle" (Vector3(0.f, 2.f, 0.f)) 1
                           { Bone.simple "ikTarget" (Vector3(0.f, 2.f, 0.f)) -1 with
                               Ik = Some ikChain }
                           { Bone.simple "follower" (Vector3(1.f, 0.f, 0.f)) -1 with
                               TranslationSource = 3
                               TranslationWeight = 0.5f } |]

                    let moveTargetMorph =
                        { Morph.vertex "pullIk" [||] with
                            BoneOffsets =
                                [| { Bone = 3
                                     Translation = Vector3(0.f, -0.5f, 0.4f)
                                     Rotation = Quaternion.Identity } |] }

                    let groupMorph =
                        { Morph.vertex "笑い" [||] with
                            GroupOffsets = [| 0, 1.f |] }

                    let source =
                        { model with
                            Bones = bones
                            Morphs = [| moveTargetMorph; groupMorph |] }

                    let evaluator = Animator.Evaluator source
                    let restPose = evaluator.Evaluate Scene.initial
                    Expect.equal restPose.MorphWeights[0] 0.f "group morph inactive in neutral state"

                    let happyPose =
                        evaluator.Evaluate
                            { Scene.initial with
                                Time = 1.0
                                Expression = Expression.Happy }

                    Expect.isGreaterThan happyPose.MorphWeights[0] 0.5f "group morph expands child bone morph weight"
                    let kneeWorld = Vector3.Transform(Vector3(0.f, 1.f, 0.f), happyPose.Matrices[1])
                    let ankleWorld = Vector3.Transform(Vector3(0.f, 2.f, 0.f), happyPose.Matrices[2])
                    let targetWorld = Vector3.Transform(Vector3(0.f, 2.f, 0.f), happyPose.Matrices[3])

                    Expect.isLessThan
                        (Vector3.Distance(ankleWorld, targetWorld))
                        0.05f
                        "CCD IK pulls effector to displaced goal"

                    Expect.isGreaterThan kneeWorld.Z 0.05f "knee joint limit bends knee forward while hip compensates"

                    let followerWorld = Vector3.Transform(Vector3(1.f, 0.f, 0.f), happyPose.Matrices[4])
                    Expect.isGreaterThan followerWorld.Z 0.1f "translation grant propagates partial displacement"
                testCase "PMX leg knees stay continuous through a lower-body sway cycle"
                <| fun () ->
                    let limitedKnee =
                        { Bone = 2
                          HasLimits = true
                          MinimumAngle = Vector3(-MathF.PI, 0.f, 0.f)
                          MaximumAngle = Vector3.Zero }

                    for kneeZ in [ 0.f; -0.05f ] do
                        let hip = Vector3(1.f, 8.f, 0.f)
                        let knee = Vector3(1.f, 4.f, kneeZ)
                        let foot = Vector3(1.f, 0.f, 0.f)

                        let chain =
                            { Target = 3
                              LoopCount = 40
                              LimitAngle = 0.5f
                              Links =
                                [| limitedKnee
                                   { limitedKnee with
                                       Bone = 1
                                       HasLimits = false } |] }

                        let source =
                            { model with
                                Bones =
                                    [| Bone.simple "下半身" (Vector3(0.f, 8.f, 0.f)) -1
                                       Bone.simple "左足" hip 0
                                       Bone.simple "左ひざ" knee 1
                                       Bone.simple "左足首" foot 2
                                       { Bone.simple "左足ＩＫ" foot -1 with
                                           Ik = Some chain } |]
                                Morphs = [||] }

                        let evaluator = Animator.Evaluator source
                        let samples = int (ceil (2. * Math.PI / 0.72 * 60.))

                        let knees =
                            Array.init (samples + 1) (fun sample ->
                                let pose =
                                    evaluator.Evaluate
                                        { Scene.initial with
                                            Time = float sample / 60. }

                                Vector3.Transform(knee, pose.Matrices[2]))

                        let jump =
                            knees
                            |> Array.pairwise
                            |> Array.map (fun (a, b) -> Vector3.Distance(a, b))
                            |> Array.max

                        Expect.isLessThan jump 0.1f (sprintf "largest knee displacement with knee Z = %g" kneeZ)

                testCase "a compressed collinear CCD chain bends in the allowed direction and reaches its target"
                <| fun () ->
                    let knee = Vector3(0.f, 1.f, 0.f)
                    let foot = Vector3(0.f, 2.f, 0.f)
                    let goal = Vector3(0.f, 1.5f, 0.f)

                    let link bone hasLimits minAngle =
                        { Bone = bone
                          HasLimits = hasLimits
                          MinimumAngle = minAngle
                          MaximumAngle = Vector3.Zero }

                    let chain =
                        { Target = 3
                          LoopCount = 160
                          LimitAngle = 0.5f
                          Links =
                            [| link 2 true (Vector3(-MathF.PI, 0.f, 0.f))
                               link 1 false Vector3.Zero
                               link 0 true Vector3.Zero |] }

                    let evaluate loops =
                        let source =
                            { model with
                                Bones =
                                    [| Bone.simple "root" Vector3.Zero -1
                                       Bone.simple "hip" Vector3.Zero 0
                                       Bone.simple "knee" knee 1
                                       Bone.simple "ankle" foot 2
                                       { Bone.simple "target" goal -1 with
                                           Ik = Some { chain with LoopCount = loops } } |]
                                Morphs = [||] }

                        (Animator.Evaluator source).Evaluate Scene.initial

                    let firstKnee = Vector3.Transform(knee, (evaluate 1).Matrices[2])
                    Expect.isGreaterThan firstKnee.Z 0.f "the initial step is in the allowed direction"
                    Expect.isLessThan firstKnee.Z 0.05f "the initial step is gentle"

                    let pose = evaluate chain.LoopCount
                    let kneeWorld = Vector3.Transform(knee, pose.Matrices[2])
                    let footWorld = Vector3.Transform(foot, pose.Matrices[3])
                    Expect.isGreaterThan kneeWorld.Z 0.5f "the knee bends forward"

                    Expect.isLessThan
                        (Vector3.Distance(footWorld, goal))
                        0.025f
                        "the foot reaches the compressed target"


                testCase "bone morph group weights above one scale the rotation"
                <| fun () ->
                    let rotation =
                        { Morph.vertex "turn" [||] with
                            BoneOffsets =
                                [| { Bone = 0
                                     Translation = Vector3.Zero
                                     Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 4.f) } |] }

                    let group =
                        { Morph.vertex "笑い" [||] with
                            GroupOffsets = [| 0, 2.f |] }

                    let source =
                        { model with
                            Bones = [| Bone.simple "root" Vector3.Zero -1 |]
                            Morphs = [| rotation; group |] }

                    let pose =
                        (Animator.Evaluator source).Evaluate
                            { Scene.initial with
                                Expression = Expression.Happy }

                    Expect.equal pose.MorphWeights[0] 2.f "the group applies twice the authored rotation"

                    Expect.isLessThan
                        (Vector3.Distance(Vector3.Transform(Vector3.UnitX, pose.Matrices[0]), Vector3.UnitY))
                        0.0001f
                        "a 45 degree rotation scales to 90 degrees"
                testCase "secondary motion resolves mid-segment capsule penetration and multi-link authored chains"
                <| fun () ->
                    // A long link from (0,0,0) to (2,0,0) swinging across a sphere at (1.0, -0.25, 0):
                    // its tip is far past the sphere, so tip-only collision would miss the mid-segment intersection.
                    let source =
                        { model with
                            Height = 4.f
                            Bones =
                                [| bone "root" Vector3.Zero -1
                                   bone "upperStrand" Vector3.Zero 0
                                   bone "lowerStrand" (Vector3(1.5f, 0.f, 0.f)) 1 |]
                            RigidBodies =
                                [| { Name = "shoulderCollider"
                                     Bone = 0
                                     Group = 0uy
                                     CollisionMask = 0xffffus
                                     Shape = 0uy
                                     Size = Vector3(0.35f, 0.f, 0.f)
                                     Position = Vector3(0.85f, -0.32f, 0.f)
                                     Rotation = Vector3.Zero
                                     Mass = 0.f
                                     LinearDamping = 0.f
                                     AngularDamping = 0.f
                                     Mode = 0uy }
                                   { Name = "strand1"
                                     Bone = 1
                                     Group = 1uy
                                     CollisionMask = 0xffffus
                                     Shape = 2uy
                                     Size = Vector3(0.06f, 1.2f, 0.f)
                                     Position = Vector3(0.75f, 0.f, 0.f)
                                     Rotation = Vector3.Zero
                                     Mass = 1.f
                                     LinearDamping = 0.5f
                                     AngularDamping = 0.5f
                                     Mode = 1uy }
                                   { Name = "strand2"
                                     Bone = 2
                                     Group = 1uy
                                     CollisionMask = 0xffffus
                                     Shape = 0uy
                                     Size = Vector3(0.05f, 0.f, 0.f)
                                     Position = Vector3(2.2f, 0.f, 0.f)
                                     Rotation = Vector3.Zero
                                     Mass = 1.f
                                     LinearDamping = 0.5f
                                     AngularDamping = 0.5f
                                     Mode = 1uy } |]
                            Joints =
                                [| { Name = "j1"
                                     BodyA = 0
                                     BodyB = 1
                                     Position = Vector3.Zero
                                     Rotation = Vector3.Zero
                                     RotationMin = Vector3(-0.7f, -0.7f, -0.7f)
                                     RotationMax = Vector3(0.7f, 0.7f, 0.7f)
                                     SpringRotation = Vector3(30.f, 30.f, 30.f) }
                                   { Name = "j2"
                                     BodyA = 1
                                     BodyB = 2
                                     Position = Vector3(1.5f, 0.f, 0.f)
                                     Rotation = Vector3.Zero
                                     RotationMin = Vector3(-0.8f, -0.8f, -0.8f)
                                     RotationMax = Vector3(0.8f, 0.8f, 0.8f)
                                     SpringRotation = Vector3(25.f, 25.f, 25.f) } |] }

                    let authored = SecondaryMotion.load source "authored"
                    Expect.equal authored.Springs.Length 2 "two chained dynamic rigid bodies converted"
                    Expect.equal authored.Colliders.Length 1 "kinematic rigid body converted to collider"
                    let evaluator = Animator.Evaluator(source, motion = authored)
                    let sphereCenter = Vector3(0.85f, -0.32f, 0.f)

                    for step in 0..240 do
                        let pose =
                            evaluator.Evaluate
                                { Scene.initial with
                                    Time = float step / 120. }

                        let midPoint = Vector3.Transform(Vector3(0.85f, 0.f, 0.f), pose.Matrices[1])

                        Expect.isGreaterThan
                            (Vector3.Distance(midPoint, sphereCenter))
                            0.38f
                            "mid-link segment stays outside shoulder sphere"

                    let authoredOptions =
                        { options with
                            Motion = Some "authored" }

                    Expect.equal
                        (AvatarOptions.toJson (Some authoredOptions) |> AvatarOptions.parse)
                        (Some authoredOptions)
                        "authored motion keyword round-trips"

                testCase "Kitty graphics frames round-trip over worker protocol and clear under modal scrims"
                <| fun () ->
                    let payload =
                        Convert.ToBase64String([| 137uy; 80uy; 78uy; 71uy; 13uy; 10uy; 26uy; 10uy |])

                    use frame = new CellFrame(2, 1, payload)

                    for i in 0..1 do
                        frame.Buffer[i * 5] <- 0x2580u
                        frame.Buffer[i * 5 + 1] <- 0x112233u
                        frame.Buffer[i * 5 + 2] <- 0x070b10u
                        frame.Buffer[i * 5 + 3] <- uint32 (i + 1)
                        frame.Buffer[i * 5 + 4] <- BitConverter.SingleToUInt32Bits 1.5f

                    let encoded = WorkerProtocol.encodeFrame frame

                    use decoded =
                        WorkerProtocol.decodeFrameWithKind WorkerProtocol.graphicsFrame 2 1 encoded

                    Expect.equal decoded.GraphicsPngBase64 (Some payload) "PNG base64 payload preserved"
                    let image = TerminalFrame.Image decoded
                    let struct (hitMat, hitY) = image.Hit(1, 0)
                    Expect.equal (hitMat, hitY) (1, 1.5f) "cell hit-testing survives alongside Kitty graphics"

                    let corrupted = Array.truncate (encoded.Length - 1) encoded

                    Expect.throwsT<InvalidDataException>
                        (fun () ->
                            use _bad =
                                WorkerProtocol.decodeFrameWithKind WorkerProtocol.graphicsFrame 2 1 corrupted

                            ())
                        "a truncated Kitty payload fails its declared length"

                    let buf1 = CellBuffer(10, 4)

                    let painter1 =
                        Painter(buf1, { X = 2; Y = 1; Width = 2; Height = 1 }, { X = 0; Y = 0; Width = 10; Height = 4 })

                    image.Draw(painter1, enableGraphics = true)
                    let frame1 = { Cells = buf1; Cursor = ValueNone }
                    let rendered1 = FrameOutput.render OutputOptions.Conservative ValueNone frame1

                    Expect.stringContains
                        rendered1
                        "\u001b_Ga=T,f=100,i=42,p=1,c=2,r=1,C=1,q=2,m=0;"
                        "Kitty APC placement emitted"

                    // Multi-chunk Kitty streams (> 2048 bytes) keep q=2 on every continuation chunk and stay outside ?2026h.
                    let bigBase64 = String('A', 5000)
                    let bigBuf = CellBuffer(10, 4)
                    bigBuf.Write(0, 0, "UI", Style.Default) |> ignore

                    let bigPainter =
                        Painter(
                            bigBuf,
                            { X = 2; Y = 1; Width = 4; Height = 2 },
                            { X = 0; Y = 0; Width = 10; Height = 4 }
                        )

                    bigPainter.PlaceGraphics(42, 0, 0, 4, 2, bigBase64, GraphicsFormat.KittyPng)

                    let syncOpts =
                        { OutputOptions.Conservative with
                            SynchronizedOutput = true }

                    let bigRendered =
                        FrameOutput.render
                            syncOpts
                            ValueNone
                            { Cells = bigBuf
                              Cursor = ValueSome(struct (1, 0)) }

                    let syncCloseIdx = bigRendered.IndexOf("\u001b[?2026l", StringComparison.Ordinal)
                    let kittyFirstIdx = bigRendered.IndexOf("\u001b_Ga=T", StringComparison.Ordinal)

                    Expect.isTrue
                        (syncCloseIdx > 0 && kittyFirstIdx > syncCloseIdx)
                        "Synchronized text update closes before streaming large graphics chunks"

                    Expect.stringContains
                        bigRendered
                        "\u001b_Gq=2,m=1;"
                        "middle continuation chunk retains quiet flag q=2"

                    Expect.stringContains
                        bigRendered
                        "\u001b_Gq=2,m=0;"
                        "final continuation chunk retains quiet flag q=2"

                    // Unchanged graphics placement is not re-transmitted on subsequent diffs.
                    let renderedUnchanged =
                        FrameOutput.render OutputOptions.Conservative (ValueSome frame1) frame1

                    Expect.equal renderedUnchanged "" "unchanged Kitty placement emits empty diff"

                    // Dimming for a modal scrim clears the graphics overlay and emits a delete command on diff.
                    let buf2 = CellBuffer(10, 4)

                    let painter2 =
                        Painter(buf2, { X = 2; Y = 1; Width = 2; Height = 1 }, { X = 0; Y = 0; Width = 10; Height = 4 })

                    image.Draw(painter2, enableGraphics = true)
                    buf2.Dim(Rgb(0uy, 0uy, 0uy), 0.5)
                    let frame2 = { Cells = buf2; Cursor = ValueNone }

                    let rendered2 =
                        FrameOutput.render OutputOptions.Conservative (ValueSome frame1) frame2

                    Expect.stringContains
                        rendered2
                        "\u001b_Ga=d,d=i,i=42,q=2\u001b\\"
                        "modal scrim deletes hardware overlay"

                    // Resizing the terminal (changing dimensions without active graphics) also deletes stale Kitty overlays.
                    let resizedBuf = CellBuffer(8, 3)

                    let resizedFrame =
                        { Cells = resizedBuf
                          Cursor = ValueNone }

                    let renderedResize =
                        FrameOutput.render OutputOptions.Conservative (ValueSome frame1) resizedFrame

                    Expect.stringContains
                        renderedResize
                        "\u001b_Ga=d,d=i,i=42,q=2\u001b\\"
                        "terminal resize deletes lingering Kitty placement"
                testCase "Graphics output covers cells at their pixel size within the pixel cap"
                <| fun () ->
                    Expect.equal (GpuRaster.graphicsOutputSize 4 2 10 20) (40, 40) "cell pixel size is used directly"
                    Expect.equal (GpuRaster.graphicsOutputSize 4 2 0 0) (4, 2) "pixel sizes clamp to at least one"

                    let width, height = GpuRaster.graphicsOutputSize 1024 256 20 40
                    Expect.isLessThanOrEqual (int64 width * int64 height) 8_388_608L "pixel cap holds"
                    Expect.isLessThanOrEqual width 8192 "width limit holds"
                    Expect.isLessThanOrEqual height 8192 "height limit holds"
                    Expect.isTrue (abs (float width / float height - 2.0) < 0.01) "aspect ratio is kept"
                testCase
                    "Sixel adaptive 64-color encoder keeps cell-sized pixels RLE-compresses and erases without Kitty APC"
                <| fun () ->
                    // 4x2 cells rendered at Windows Terminal 10x20 cell pixels (40x40 source and output).
                    let cols, rows = 4, 2
                    let srcW, srcH = GpuRaster.graphicsOutputSize cols rows 10 20
                    let samples = Array.zeroCreate<uint32> (srcW * srcH * 2)

                    // Populate > 300 distinct gradient colors plus a bright cyan eye highlight to exercise 256-box median cut.
                    for y = 0 to srcH - 1 do
                        for x = 0 to srcW - 1 do
                            let r, g, b =
                                if x >= 15 && x <= 24 && y >= 12 && y <= 27 then
                                    99, 224, 200
                                else
                                    (x * 7) &&& 255, (y * 8) &&& 255, ((x + y) * 4) &&& 255

                            samples[(y * srcW + x) * 2] <- uint32 r ||| (uint32 g <<< 8) ||| (uint32 b <<< 16)

                    let encoder = SixelCodec.Encoder()
                    let struct (utf8Buf, utf8Len) = encoder.EncodeUtf8 srcW srcH samples

                    use frame =
                        new CellFrame(
                            cols,
                            rows,
                            pooledPngBase64Utf8 = utf8Buf,
                            pooledPngBase64Utf8Length = utf8Len,
                            graphicsFormat = GraphicsFormat.SixelDcs
                        )

                    for i in 0 .. cols * rows - 1 do
                        frame.Buffer[i * 5] <- 0x2580u
                        frame.Buffer[i * 5 + 1] <- 0x99aabbu
                        frame.Buffer[i * 5 + 2] <- 0x070b10u
                        frame.Buffer[i * 5 + 3] <- 2u
                        frame.Buffer[i * 5 + 4] <- BitConverter.SingleToUInt32Bits 4.25f

                    Expect.equal frame.GraphicsPngBase64 None "Sixel frame does not masquerade as Kitty PNG"
                    let sixelText = frame.GraphicsPayload.Value

                    Expect.stringStarts
                        sixelText
                        "\u001bP0;1;0q\"1;1;40;40#"
                        "DCS header specifies P2=1 and 40x40 raster attributes"

                    Expect.isTrue (sixelText.EndsWith("\u001b\\", StringComparison.Ordinal)) "Sixel ends with ST"
                    Expect.isFalse (sixelText.EndsWith("-\u001b\\", StringComparison.Ordinal)) "no trailing graphics LF"
                    Expect.stringContains sixelText "!" "RLE compression active"

                    let struct (decW, decH, rgb) = decodeSixel sixelText
                    Expect.equal (decW, decH) (40, 40) "decoded raster matches 4x2 cells at 10x20 px"
                    let centerIdx = (20 * decW + 20) * 3

                    Expect.isTrue
                        (abs (int rgb[centerIdx] - 99) <= 8
                         && abs (int rgb[centerIdx + 1] - 224) <= 8
                         && abs (int rgb[centerIdx + 2] - 200) <= 8)
                        "median-cut preserves saturated cyan feature accurately"


                    let wire = WorkerProtocol.encodeFrame frame

                    use decoded =
                        WorkerProtocol.decodeFrameWithKind WorkerProtocol.sixelFrame cols rows wire

                    Expect.equal decoded.GraphicsFormat GraphicsFormat.SixelDcs "Sixel format preserved across IPC"
                    Expect.equal decoded.GraphicsPayload (Some sixelText) "Sixel payload preserved across IPC"
                    let image = TerminalFrame.Image decoded
                    let struct (hitMat, hitY) = image.Hit(2, 1)
                    Expect.equal (hitMat, hitY) (1, 4.25f) "cell hit-testing survives alongside Sixel graphics"

                    let injected = Array.copy wire
                    injected[injected.Length - 2] <- byte '?'

                    Expect.throwsT<InvalidDataException>
                        (fun () ->
                            use _bad =
                                WorkerProtocol.decodeFrameWithKind WorkerProtocol.sixelFrame cols rows injected

                            ())
                        "a malformed Sixel terminator fails framing"

                    // Bottom-touching placement (Row = 2, Rows = 2 on Height = 4) wraps DCS in ?8452h/?8452l and erases cleanly via cell repaint.
                    let buf1 = CellBuffer(10, 4)

                    let painter1 =
                        Painter(
                            buf1,
                            { X = 1
                              Y = 2
                              Width = cols
                              Height = rows },
                            { X = 0; Y = 0; Width = 10; Height = 4 }
                        )

                    image.Draw(painter1, enableGraphics = true)
                    let frame1 = { Cells = buf1; Cursor = ValueNone }
                    let rendered1 = FrameOutput.render OutputOptions.Conservative ValueNone frame1

                    Expect.stringContains
                        rendered1
                        "\u001b[?8452h"
                        "bottom-edge Sixel enables XTSIXELSCROLL cursor-right guard"

                    Expect.stringContains rendered1 sixelText "Sixel DCS emitted"

                    Expect.isFalse
                        (rendered1.Contains("\u001b_G", StringComparison.Ordinal))
                        "no Kitty APC in Sixel output"

                    Expect.isFalse
                        (rendered1.Contains("▀", StringComparison.Ordinal))
                        "underlying cells skipped while covered"

                    let buf2 = CellBuffer(10, 4)

                    let painter2 =
                        Painter(
                            buf2,
                            { X = 1
                              Y = 2
                              Width = cols
                              Height = rows },
                            { X = 0; Y = 0; Width = 10; Height = 4 }
                        )

                    image.Draw(painter2, enableGraphics = true)
                    buf2.Dim(Rgb(0uy, 0uy, 0uy), 0.5)
                    let frame2 = { Cells = buf2; Cursor = ValueNone }

                    let rendered2 =
                        FrameOutput.render OutputOptions.Conservative (ValueSome frame1) frame2

                    Expect.isFalse
                        (rendered2.Contains("\u001b_G", StringComparison.Ordinal))
                        "scrim removal emits no Kitty APC"

                    Expect.stringContains rendered2 "▀▀▀▀" "uncovered cells repaint to erase Sixel bitmap" ]
          testList
              "integration"
              [ testCaseTask "PMX retains SDEF control points and rejects nonfinite controls"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let path = Path.Combine(root, "sdef.pmx")

                                    let control =
                                        { Center = Vector3(1.f, 2.f, 3.f)
                                          Radius0 = Vector3(4.f, 5.f, 6.f)
                                          Radius1 = Vector3(7.f, 8.f, 9.f) }

                                    writePmxWithSdef (Some control) path [ 3 ] [] []
                                    let loaded = Model.load path
                                    Expect.equal loaded.Vertices[0].Sdef (Some control) "no skipped deformation data"

                                    Expect.equal
                                        loaded.Vertices[0].Weights
                                        [| 0.6f; 1.f - 0.6f |]
                                        "SDEF weight retained"

                                    writePmxWithSdef
                                        (Some
                                            { control with
                                                Center = Vector3(Single.NaN, 0.f, 0.f) })
                                        path
                                        [ 3 ]
                                        []
                                        []

                                    return
                                        Expect.throws
                                            (fun () -> Model.load path |> ignore)
                                            "bad control rejected before GPU upload"
                                })

                    }
                testCaseTask "PMX height uses both bounds and malformed vertices are rejected"
                <| fun () ->
                    temporary (fun root ->
                        task {
                            let path = Path.Combine(root, "bounds.pmx")
                            writePmx path [ 3 ] [] None
                            let bytes = File.ReadAllBytes path
                            let first = 17 + 4 * 4 + "fixture".Length + 4
                            let stride = 8 * 4 + 1 + 4 + 4

                            let put offset (value: float32) =
                                System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(
                                    bytes.AsSpan(offset, 4),
                                    value
                                )

                            for i in 0..2 do
                                put (first + i * stride + 4) (if i = 1 then -5.f else -7.f)

                            File.WriteAllBytes(path, bytes)
                            Expect.equal (Model.load path).Height 2.f "height is invariant under translation"

                            for offset in [ 0; 12; 24; stride - 4 ] do
                                let old = BitConverter.ToSingle(bytes, first + offset)
                                put (first + offset) Single.NaN
                                File.WriteAllBytes(path, bytes)
                                Expect.throws (fun () -> Model.load path |> ignore) "nonfinite vertex attribute"
                                put (first + offset) old

                            put (first + stride + 4) -7.f
                            File.WriteAllBytes(path, bytes)
                            Expect.throws (fun () -> Model.load path |> ignore) "zero-height model"
                        })
                testCaseTask "material profiles bind exact PMX bytes and disambiguate duplicate material names"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let modelPath = Path.Combine(root, "fixture.pmx")
                                    writePmx modelPath [ 3; 0 ] [] None
                                    let loaded = Model.load modelPath

                                    let digest =
                                        Convert.ToHexString(
                                            System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes modelPath)
                                        )

                                    Expect.equal
                                        loaded.SourceSha256
                                        (Some digest)
                                        "fingerprint describes admitted PMX bytes"

                                    let profilePath = Path.Combine(root, "materials.json")

                                    let lighting =
                                        {| direction = [| -0.3f; 0.5f; -0.8f |]
                                           key = 1.2f
                                           fill = 0.3f
                                           rim = 0.1f
                                           shadow = 0.6f
                                           exposure = 1.f |}

                                    let json =
                                        JsonSerializer.Serialize
                                            {| model = loaded.Name
                                               modelSha256 = digest
                                               lighting = lighting
                                               materials =
                                                [| {| index = 0
                                                      name = "material"
                                                      role = "face" |}
                                                   {| index = 1
                                                      name = "material"
                                                      role = "hair" |} |] |}

                                    File.WriteAllText(profilePath, json)

                                    let settings = MaterialProfile.load loaded (Some profilePath)

                                    Expect.equal
                                        (settings.Materials |> Array.map _.Role)
                                        [| MaterialProfile.Role.Face; MaterialProfile.Role.Hair |]
                                        "explicit indexed roles"

                                    Expect.notEqual
                                        settings.Materials[0].Surface
                                        settings.Materials[1].Surface
                                        "duplicate names retain distinct settings"

                                    Expect.equal
                                        settings.Lighting[12..15]
                                        [| 0.f; 0.f; 0.f; 0.f |]
                                        "new lighting defaults stay disabled"

                                    Expect.equal
                                        settings.Materials[0].Layers[4..7]
                                        (Array.zeroCreate 4)
                                        "paint defaults off"

                                    Expect.equal settings.Materials[0].Toon (Array.zeroCreate 8) "Toon defaults off"

                                    let toonJson =
                                        json.Replace(
                                            "\"role\":\"face\"",
                                            "\"role\":\"face\",\"toon\":{\"shadeColor\":[0.8,0.6,0.7],\"shift\":-0.1}"
                                        )

                                    File.WriteAllText(profilePath, toonJson)
                                    let toon = MaterialProfile.load loaded (Some profilePath)

                                    Expect.equal
                                        toon.Materials[0].Toon
                                        [| 0.8f; 0.6f; 0.7f; 1.f; -0.1f; 0.2f; 0.f; 0.f |]
                                        "explicit tint and shift retain bounded defaults"

                                    Expect.equal
                                        toon.Materials[1].Toon
                                        (Array.zeroCreate 8)
                                        "Toon applies only to its material"

                                    let painted =
                                        json.Replace(
                                            "\"role\":\"face\"",
                                            "\"role\":\"face\",\"paintColor\":[0.2,0.5,0.7]"
                                        )

                                    File.WriteAllText(profilePath, painted)

                                    let paint = MaterialProfile.load loaded (Some profilePath)

                                    Expect.equal
                                        paint.Materials[0].Layers[4..7]
                                        [| 0.2f; 0.5f; 0.7f; 1.f |]
                                        "explicit pigment"

                                    let extended =
                                        json.Replace(
                                            "\"key\":1.2",
                                            "\"key\":1.2,\"reflection\":0.9,\"sourceRadius\":0.2"
                                        )

                                    File.WriteAllText(profilePath, extended)

                                    let studio = MaterialProfile.load loaded (Some profilePath)

                                    Expect.equal
                                        studio.Lighting[12..13]
                                        [| 0.9f; 0.2f |]
                                        "explicit studio reflection and angular radius"

                                    let reject name (content: string) =
                                        File.WriteAllText(profilePath, content)

                                        Expect.throws
                                            (fun () -> MaterialProfile.load loaded (Some profilePath) |> ignore)
                                            name

                                    reject "wrong model fingerprint" (json.Replace(digest, String.replicate 64 "0"))

                                    reject "unknown root field" ("{\"extra\":0," + json.Substring(1))

                                    reject
                                        "duplicate root field"
                                        (json.Replace(
                                            "\"modelSha256\":",
                                            $"\"modelSha256\":\"{digest}\",\"modelSha256\":"
                                        ))

                                    reject "former version field" ("{\"version\":2," + json.Substring(1))
                                    reject "duplicate material index" (json.Replace("\"index\":1", "\"index\":0"))

                                    reject
                                        "wrong material name"
                                        (json.Replace("\"name\":\"material\"", "\"name\":\"different\""))

                                    reject "unknown role" (json.Replace("\"role\":\"face\"", "\"role\":\"unknown\""))

                                    for band in
                                        [ "null"
                                          "{}"
                                          "{\"shadeColor\":[0.8,0.6]}"
                                          "{\"shadeColor\":[0.8,-0.1,0.6]}"
                                          "{\"shadeColor\":[0.8,1.1,0.6]}"
                                          "{\"shadeColor\":[0.8,0.6,0.7],\"shift\":1.01}"
                                          "{\"shadeColor\":[0.8,0.6,0.7],\"shift\":-1.01}"
                                          "{\"shadeColor\":[0.8,0.6,0.7],\"softness\":-0.1}"
                                          "{\"shadeColor\":[0.8,0.6,0.7],\"weight\":1.1}"
                                          "{\"shadeColor\":[0.8,0.6,0.7],\"weight\":1,\"weight\":0}"
                                          "{\"shadeColor\":[0.8,0.6,0.7],\"extra\":0}" ] do
                                        reject
                                            "invalid Toon controls"
                                            (json.Replace("\"role\":\"face\"", "\"role\":\"face\",\"toon\":" + band))

                                    for fields in
                                        [ "\"paintColor\":[0.2,0.3]"
                                          "\"paintColor\":[0.2,0.3,1.1]"
                                          "\"paintColor\":[0.2,0.3,0.4],\"paintWeight\":-0.1"
                                          "\"paintColor\":[0.2,0.3,0.4],\"paintWeight\":1.1"
                                          "\"paintWeight\":0.5" ] do
                                        reject
                                            "invalid pigment"
                                            (json.Replace("\"role\":\"face\"", "\"role\":\"face\"," + fields))

                                    reject
                                        "duplicate role"
                                        (json.Replace("\"role\":\"face\"", "\"role\":\"face\",\"role\":\"hair\""))

                                    reject
                                        "invalid roughness"
                                        (json.Replace("\"role\":\"face\"", "\"role\":\"face\",\"roughness\":-1"))

                                    reject
                                        "unknown lighting field"
                                        (json.Replace("\"key\":1.2", "\"key\":1.2,\"unknown\":1"))

                                    reject
                                        "removed shadowSamples field"
                                        (json.Replace("\"key\":1.2", "\"key\":1.2,\"shadowSamples\":16"))

                                    reject
                                        "removed tonemap field"
                                        (json.Replace("\"key\":1.2", "\"key\":1.2,\"tonemap\":\"agx\""))

                                    for field, value in
                                        [ "reflection", "-0.1"
                                          "reflection", "4.1"
                                          "sourceRadius", "-0.1"
                                          "sourceRadius", "0.36" ] do
                                        reject
                                            "invalid studio lighting range"
                                            (json.Replace("\"key\":1.2", "\"key\":1.2,\"" + field + "\":" + value))

                                    reject "oversized profile" (String.replicate (1024 * 1024 + 1) " ")
                                    File.WriteAllText(profilePath, json)

                                    Expect.throws
                                        (fun () ->
                                            MaterialProfile.load
                                                { loaded with SourceSha256 = None }
                                                (Some profilePath)
                                            |> ignore)
                                        "unidentified model cannot use a pinned profile"

                                    let namedMaterials =
                                        JsonSerializer.Serialize
                                            {| model = loaded.Name
                                               modelSha256 = digest
                                               lighting = lighting
                                               materials =
                                                {| material =
                                                    {| roughness = 0.4f
                                                       metalness = 0.f
                                                       reflectance = 0.03f
                                                       wrap = 0.2f
                                                       authoredBlend = 0.25f |} |} |}

                                    return reject "materials require an indexed array" namedMaterials
                                })

                    }
                testCaseTask "texture decoding preserves RGBA and rejects oversized dimensions before decoding"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let path = Path.Combine(root, "two-pixels.bmp")
                                    writeTwoPixelBmp path
                                    let budget = TextureBudget()
                                    let image = TextureImage.load budget 8192 path
                                    Expect.equal (image.Width, image.Height) (2, 1) "dimensions"
                                    Expect.equal image.Pixels[0] (Rgba32(255uy, 0uy, 0uy, 255uy)) "red pixel"
                                    Expect.equal image.Pixels[1] (Rgba32(0uy, 0uy, 255uy, 255uy)) "blue pixel"

                                    Expect.throwsT<InvalidOperationException>
                                        (fun () -> TextureImage.load budget 1 path |> ignore)
                                        "dimension admission"

                                    budget.Reserve(268435456L - 2L)

                                    Expect.throwsT<InvalidOperationException>
                                        (fun () -> TextureImage.load budget 8192 path |> ignore)
                                        "all decoded maps share one budget"

                                    let modelPath = Path.Combine(root, "fixture.pmx")
                                    writePmx modelPath [ 3 ] [] (Some "two-pixels.bmp")
                                    let loaded = Model.load modelPath
                                    Expect.equal loaded.Textures.Length 1 "opaque Toon and albedo share storage"

                                    Expect.equal
                                        loaded.Materials[0].Texture
                                        loaded.Materials[0].ToonTexture
                                        "shared opaque index"

                                    File.WriteAllBytes(path, [| 0uy; 1uy |])

                                    return
                                        Expect.throws
                                            (fun () -> TextureImage.load (TextureBudget()) 8192 path |> ignore)
                                            "invalid texture"
                                })

                    }
                testCaseTask "all shared Toon slots use distinct budgeted built-in ramps"
                <| fun () ->
                    temporary (fun root ->
                        task {
                            let path = Path.Combine(root, "all-slots.pmx")
                            writeTwoPixelBmp (Path.Combine(root, "Toon01.BMP"))
                            writePmxFixture ([ 0..9 ] @ [ 0 ]) None path (3 :: List.replicate 10 0) [] [ "toon01.bmp" ]
                            let model = Model.load path
                            Expect.equal model.Textures.Length 11 "one local texture and one ramp per shared slot"
                            Expect.equal model.Materials[0].ToonTexture model.Materials[10].ToonTexture "reused slot"

                            let albedo = model.Textures[model.Materials[0].Texture]
                            Expect.equal albedo[0, 0] (Rgba32(255uy, 0uy, 0uy, 255uy)) "mixed-case local albedo"

                            let ramps =
                                model.Materials[0..9]
                                |> Array.map (fun material -> model.Textures[material.ToonTexture])

                            let white = Rgba32(255uy, 255uy, 255uy, 255uy)

                            let shadows =
                                ramps
                                |> Array.map (fun ramp ->
                                    Expect.equal (ramp.Width, ramp.Height) (1, 256) "built-in ramp dimensions"
                                    let bottom = ramp[0, ramp.Height - 1]
                                    Expect.equal ramp[0, 0] white "the top is lit white"
                                    Expect.notEqual bottom white "the bottom provides the studio shadow tint"

                                    Expect.isTrue
                                        (ramp.Pixels |> Array.forall (fun pixel -> pixel.A = 255uy))
                                        "opaque ramp"

                                    Expect.isTrue
                                        (ramp.Pixels
                                         |> Array.pairwise
                                         |> Array.forall (fun (lit, shade) ->
                                             lit.R >= shade.R && lit.G >= shade.G && lit.B >= shade.B))
                                        "shading darkens monotonically"

                                    bottom)

                            Expect.equal
                                (shadows |> Array.distinct |> Array.length)
                                10
                                "slots have distinct shadow tints"

                            let transitionWidth slot =
                                ramps[slot].Pixels
                                |> Array.filter (fun pixel -> pixel <> white && pixel <> shadows[slot])
                                |> Array.length

                            Expect.isGreaterThan (transitionWidth 0) (transitionWidth 9) "soft to crisp transitions"

                            let decodedPixels =
                                model.Textures |> Array.sumBy (fun ramp -> int64 ramp.Pixels.Length)

                            let budget = Model.textureBudget model
                            budget.Reserve(268435456L - decodedPixels)

                            Expect.throwsT<InvalidOperationException>
                                (fun () -> budget.Reserve 1L)
                                "ramps count in the budget"
                        })

                testCaseTask "shared Toon ramps are reserved before local texture decoding"
                <| fun () ->
                    temporary (fun root ->
                        task {
                            // The PNG advertises 8192 by 8192 pixels and has no image data to decode.
                            let header =
                                Convert.FromBase64String "iVBORw0KGgoAAAANSUhEUgAAIAAAACAACAIAAAD9yF0OAAAAAElFTkSuQmCC"

                            let textures = [ "a.png"; "b.png"; "c.png"; "d.png" ]

                            for texture in textures do
                                File.WriteAllBytes(Path.Combine(root, texture), header)

                            let path = Path.Combine(root, "full-budget.pmx")
                            writePmxFixture [ 0 ] None path [ 3 ] [] textures

                            Expect.throwsC (fun () -> Model.load path |> ignore) (fun error ->
                                Expect.stringContains
                                    error.Message
                                    "combined 256 Mi-pixel budget"
                                    "reserve the ramp before decoding")
                        })

                testCaseTask "transparent albedo retains alpha while its local Toon uses a budgeted opaque copy"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    writeTransparentTga (Path.Combine(root, "transparent.tga"))
                                    let path = Path.Combine(root, "fixture.pmx")
                                    writePmx path [ 3 ] [] (Some "transparent.tga")
                                    let loaded = Model.load path
                                    Expect.equal loaded.Textures.Length 2 "different alpha roles need distinct storage"
                                    let material = loaded.Materials[0]
                                    Expect.equal loaded.Textures[material.Texture].Pixels[0].A 128uy "albedo alpha"

                                    Expect.equal
                                        loaded.Textures[material.ToonTexture].Pixels[0]
                                        (Rgba32(10uy, 20uy, 30uy, 255uy))
                                        "opaque Toon"

                                    let budget = Model.textureBudget loaded
                                    budget.Reserve(268435456L - 2L)

                                    return
                                        Expect.throwsT<InvalidOperationException>
                                            (fun () -> budget.Reserve 1L)
                                            "retained copy counts toward later profile budget"
                                })

                    }
                testCaseTask "PMX admission enforces picking capacity and complete material triangles before assets"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let path = Path.Combine(root, "fixture.pmx")
                                    writePmx path (3 :: List.replicate 254 0) [] None
                                    let loaded = Model.load path
                                    Expect.equal loaded.Materials.Length 255 "highest picking ID is supported"
                                    Expect.isTrue loaded.Materials[0].DoubleSided "authored sidedness survives import"

                                    for ranges, expected in
                                        [ [], "1 to 255"
                                          3 :: List.replicate 255 0, "1 to 255"
                                          [ 1; 2 ], "triangle range"
                                          [ 3; 3 ], "triangle range" ] do
                                        writePmx path ranges [] (Some "missing.png")
                                        let error = Expect.throwsC (fun () -> Model.load path |> ignore) id
                                        Expect.stringContains error.Message expected "reject before texture access"

                                    return ()
                                })

                    }
                testCaseTask "PMX admission bounds total Morph entries and file size"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let path = Path.Combine(root, "fixture.pmx")
                                    writePmx path [ 3 ] [ 500000; 500000 ] None
                                    Expect.equal (Model.load path).Morphs.Length 2 "exact combined Morph limit"
                                    writePmx path [ 3 ] [ 500000; 500001 ] None
                                    let error = Expect.throwsC (fun () -> Model.load path |> ignore) id
                                    Expect.stringContains error.Message "PMX count" "combined Morph limit"
                                    use file = File.OpenWrite path
                                    file.SetLength(128L * 1024L * 1024L + 1L)
                                    file.Dispose()

                                    return
                                        Expect.throwsT<InvalidOperationException>
                                            (fun () -> Model.load path |> ignore)
                                            "file admission"
                                })

                    }
                testCaseTask "avatar configuration survives unrelated preference saves"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let path = Path.Combine(root, "tui.json")

                                    let initial =
                                        { ClientPreferences.defaults with
                                            avatar = Some options }

                                    ClientPresentationFixture.writePreferences path initial
                                    |> Result.defaultWith failtest

                                    let loaded = ClientPreferences.load path |> Result.defaultWith failtest

                                    ClientPresentationFixture.writePreferences path loaded
                                    |> Result.defaultWith failtest

                                    return
                                        Expect.equal
                                            ((ClientPreferences.load path |> Result.defaultWith failtest).avatar)
                                            (Some options)
                                            "startup options preserved"
                                })

                    }
                testCaseTask "disabled avatar never creates a renderer"
                <| fun () ->
                    task {
                        do!
                            withClient false false (fun _ _ _ created _ ->
                                task { return Expect.equal (created ()) 0 "ordinary TUI has no GPU dependency" })

                    }
                testCaseTask "real conversation receives streaming text alongside avatar and survives resize"
                <| fun () ->
                    task {
                        do!
                            withClient true false (fun device peer renderer created token ->
                                task {
                                    return!
                                        task {
                                            do! waitFor "avatar frame" (fun () -> device.Contains "AAAAAAAA")

                                            Expect.equal (created ()) 1 "one worker per client"

                                            do!
                                                peer.Notify(
                                                    Notification.Delta(
                                                        "main",
                                                        Some "call-avatar",
                                                        false,
                                                        "Actual backend stream"
                                                    ),
                                                    token
                                                )


                                            do!
                                                waitFor "backend stream" (fun () ->
                                                    device.Contains "Actual backend stream")

                                            do! waitFor "stream animation" (fun () -> renderer.Speaking)
                                            device.Push "draft remains"
                                            do! waitFor "draft" (fun () -> device.Contains "draft remains")
                                            device.Resize(80, 21)

                                            do!
                                                waitFor "small window" (fun () ->
                                                    not (device.Contains "AAAAAAAA")
                                                    && device.Contains "draft remains")

                                            device.Resize(100, 45)

                                            return!
                                                waitFor "restored avatar" (fun () ->
                                                    device.Contains "AAAAAAAA" && device.Contains "draft remains")

                                        }
                                })

                    }
                testCaseTask "multiline and wrapped drafts retain editor space beside the avatar"
                <| fun () ->
                    task {
                        let mutable app: UiApp option = None

                        do!
                            withClientAttached
                                (fun value -> app <- Some value)
                                ClientPreferences.defaults
                                true
                                false
                                (fun device _ renderer _ _ ->
                                    task {
                                        do! waitFor "avatar frame" (fun () -> device.Contains "AAAAAAAA")
                                        device.Resize(100, 29)

                                        do!
                                            waitFor "compact cameo" (fun () ->
                                                renderer.Request.Rows = 13
                                                && (app.Value.Bounds "footer.padding"
                                                    |> Option.exists (fun b -> b.Y = 28)))

                                        let initialRows = renderer.Request.Rows

                                        let editorHeight () =
                                            app.Value.Bounds ComposerControl.Editor.key |> Option.map _.Height

                                        let lines = [ for i in 1..6 -> sprintf "draft-line-%d" i ]

                                        let paste text =
                                            device.Push("\u001b[200~" + text + "\u001b[201~")

                                        paste (String.concat "\n" lines)

                                        do!
                                            waitFor "six visible input rows" (fun () ->
                                                editorHeight () = Some 6 && List.forall device.Contains lines)


                                        do!
                                            waitFor "avatar yields space to the editor" (fun () ->
                                                renderer.Request.Rows < initialRows)

                                        device.Resize(80, 27)

                                        do!
                                            waitFor "small window keeps six input rows" (fun () ->
                                                not (device.Contains "AAAAAAAA")
                                                && editorHeight () = Some 6
                                                && List.forall device.Contains lines)

                                        device.Resize(100, 45)
                                        let tallRows = 21

                                        do!
                                            waitFor "avatar and draft restored" (fun () ->
                                                device.Contains "AAAAAAAA" && List.forall device.Contains lines)

                                        device.Push "\u0003"

                                        do!
                                            waitFor "draft cleared" (fun () ->
                                                editorHeight () = Some 1
                                                && renderer.Request.Rows = tallRows
                                                && not (device.Contains "draft-line-1"))

                                        paste (String.replicate 500 "x")

                                        do!
                                            waitFor "automatic wrapping uses six rows" (fun () ->
                                                editorHeight () = Some 6)

                                        device.Push "\u0003"

                                        return!
                                            waitFor "stage regains space after clearing" (fun () ->
                                                editorHeight () = Some 1 && renderer.Request.Rows = tallRows)

                                    })

                    }
                testCaseTask "async renderer failure disposes the view and leaves the conversation usable"
                <| fun () ->
                    task {
                        do!
                            withClient true true (fun device peer renderer _ token ->
                                task {
                                    return!
                                        task {
                                            try
                                                do!
                                                    waitFor "avatar failure" (fun () ->
                                                        device.Contains "Avatar disabled: synthetic GPU failure")

                                            with error ->
                                                failtestf "%s. Screen: %s" error.Message device.Text

                                            do!
                                                waitFor "failed renderer disposed during the session" (fun () ->
                                                    renderer.Disposed)

                                            do!
                                                peer.Notify(
                                                    Notification.Delta(
                                                        "main",
                                                        Some "call-after-failure",
                                                        false,
                                                        "Backend still works"
                                                    ),
                                                    token
                                                )


                                            do!
                                                waitFor "backend after GPU failure" (fun () ->
                                                    device.Contains "Backend still works")

                                            device.Push "usable draft"

                                            return!
                                                waitFor "composer after GPU failure" (fun () ->
                                                    device.Contains "usable draft")

                                        }
                                })

                    }
                testCaseTask "prototype actions and picking coexist with the real composer"
                <| fun () ->
                    task {
                        do!
                            withClient true false (fun device _ renderer _ _ ->
                                task {
                                    do! waitFor "avatar stage" (fun () -> device.Contains "AAAAAAAA")

                                    Expect.equal
                                        renderer.Request.Rows
                                        21
                                        "TopCameo expands proportionally while reserving 1 row for the visible stage bar"

                                    device.Push "retained draft"
                                    do! waitFor "draft" (fun () -> device.Contains "retained draft")

                                    let key bytes predicate =
                                        task {
                                            device.Push bytes

                                            do! waitFor "avatar action" (fun () -> predicate renderer.Request.State)


                                            return
                                                Expect.isTrue
                                                    (device.Contains "retained draft")
                                                    "avatar controls preserve the draft"
                                        }

                                    // Click character head -> happy nod + gaze; click body -> wave.
                                    do!
                                        key "\u001b[<0;21;4M\u001b[<0;21;4m" (fun state ->
                                            state.Action = Galatea.Avatar.Action.Nod && state.Gaze <> Vector2.Zero)

                                    do!
                                        key "\u001b[<0;25;15M\u001b[<0;25;15m" (fun state ->
                                            state.Action = Galatea.Avatar.Action.Wave)

                                    // Clicking stage focuses it: Tab cycles framing, Space pauses/resumes, Shift+Right pans.
                                    do! key "\t" (fun state -> state.Composition = Composition.Close)
                                    do! key "\t" (fun state -> state.Composition = Composition.Full)

                                    device.Push " "
                                    do! waitFor "paused clock" (fun () -> not renderer.Request.Animating)
                                    device.Push " "
                                    do! waitFor "resumed clock" (fun () -> renderer.Request.Animating)

                                    device.Push "\u001b[<0;3;12M\u001b[<0;3;12m\u001b[1;2C"
                                    do! waitFor "focused keyboard pan" (fun () -> renderer.Request.State.Pan.X > 0.f)

                                    Expect.equal
                                        renderer.Request.State.Action
                                        Galatea.Avatar.Action.Wave
                                        "background does not trigger a greeting"

                                    // Double-clicking the character resets camera framing and pan.
                                    do!
                                        key
                                            "\u001b[<0;21;4M\u001b[<0;21;4m\u001b[<0;21;4M\u001b[<0;21;4m"
                                            (fun state ->
                                                state.Composition = Composition.UpperBody && state.Pan = Vector3.Zero)

                                    // Omni-palette toggles diagnostics without dedicated shortcut clutter while preserving draft.
                                    device.Push "\u0010Avatar: Diagnostics\r"
                                    do! waitFor "renderer help" (fun () -> device.Contains "Renderer: Synthetic GPU")
                                    device.Push "\u0010Avatar: Diagnostics\r"

                                    do!
                                        waitFor "help closed" (fun () ->
                                            not (device.Contains "Renderer: Synthetic GPU"))

                                    // Return focus from stage to composer via click/Enter and continue typing draft.
                                    device.Push "\u001b[<0;3;12M\u001b[<0;3;12m\r appended"

                                    return!
                                        waitFor "return to composer" (fun () ->
                                            device.Contains "retained draft appended")

                                })

                    }
                testCaseTask "a drawer hides the cameo and preserves the wide Split stage"
                <| fun () ->
                    task {
                        do!
                            withClientPreferences ClientPreferences.defaults true false (fun device _ _ _ _ ->
                                task {
                                    do! waitFor "avatar frame" (fun () -> device.Contains "AAAAAAAA")
                                    device.Push "\u0010settings\r"

                                    do!
                                        waitFor "Config hides the cameo" (fun () ->
                                            device.Contains "Config" && not (device.Contains "AAAAAAAA"))

                                    device.Resize(136, 38)

                                    do!
                                        waitFor "wide Split stage beside Config" (fun () ->
                                            device.Contains "Config" && device.Contains "AAAAAAAA")

                                    device.Push "\u001b"

                                    return!
                                        waitFor "stage stays visible after closing Config" (fun () ->
                                            device.Contains "AAAAAAAA" && not (device.Contains "◂Config▸"))
                                })

                    }
                testCaseTask
                    "slash command Render mode cycles Full Braille and Kitty Graphics live and cleans up Kitty overlay"
                <| fun () ->
                    task {
                        do!
                            withClientPreferences ClientPreferences.defaults true false (fun device _ renderer _ _ ->
                                task {
                                    device.Resize(136, 38)

                                    do!
                                        waitFor "initial Full mode frame" (fun () ->
                                            renderer.Count > 0
                                            && renderer.Request.State.Mode = AvatarRenderMode.Full
                                            && device.Contains "AAAAAAAA")

                                    // Slash menu /Render mode: Full -> Braille
                                    device.Push "/Render mode\r"

                                    do!
                                        waitFor "live Braille mode frame" (fun () ->
                                            renderer.Request.State.Mode = AvatarRenderMode.Braille
                                            && device.Contains "⣿⣿⣿⣿")

                                    // Slash menu /Render mode: Braille -> Graphics
                                    device.Push "/Render mode\r"

                                    do!
                                        waitFor "live Kitty Graphics placement" (fun () ->
                                            renderer.Request.State.Mode = AvatarRenderMode.Graphics
                                            && device.Output.Contains(
                                                "\u001b_Ga=T,f=100,i=42,p=1,c=59,r=37",
                                                StringComparison.Ordinal
                                            ))

                                    // Slash menu /Render mode: Graphics -> Full (must delete Kitty image 42 and restore cells)
                                    device.Push "/Render mode\r"

                                    return!
                                        waitFor "live return to Full deletes Kitty placement" (fun () ->
                                            renderer.Request.State.Mode = AvatarRenderMode.Full
                                            && device.Contains "AAAAAAAA"
                                            && device.Output.Contains(
                                                "\u001b_Ga=d,d=i,i=42,q=2\u001b\\",
                                                StringComparison.Ordinal
                                            ))
                                })
                    }
                testCaseTask
                    "wide LeftStage probes Kitty graphics deletes on modal scrim and outside-clicking dimmed stage closes modal"
                <| fun () ->
                    task {
                        let autoPrefs =
                            { ClientPreferences.defaults with
                                avatar =
                                    Some
                                        { options with
                                            Display = AvatarDisplay.Auto } }

                        // 1. In a plain/multiplexed terminal with neither Kitty nor Sixel replies, Auto falls back cleanly to Full cells.
                        do!
                            withClientPreferences autoPrefs true false (fun device _ renderer _ _ ->
                                task {
                                    device.Resize(136, 38)

                                    return!
                                        waitFor
                                            "non-graphics terminal falls back to Full cells without blank stage"
                                            (fun () ->
                                                renderer.Count > 0
                                                && renderer.Request.State.Mode = AvatarRenderMode.Full
                                                && device.Contains "AAAAAAAA"
                                                && not (
                                                    device.Output.Contains("\u001b_Ga=T", StringComparison.Ordinal)
                                                ))
                                })

                        // 2. When terminal answers Kitty a=q probe, Auto activates Kitty PNG and root modal scrim blocks/closes on stage click.
                        do!
                            withClientTerminalFull
                                (Some true)
                                None
                                None
                                ignore
                                autoPrefs
                                true
                                false
                                (fun device _ renderer _ _ ->
                                    task {
                                        device.Resize(136, 38)

                                        do!
                                            waitFor "wide LeftStage Kitty placement" (fun () ->
                                                renderer.Count > 0
                                                && renderer.Request.Columns = 59
                                                && renderer.Request.Rows = 37
                                                && device.Output.Contains(
                                                    "\u001b_Ga=T,f=100,i=42,p=1,c=59,r=37",
                                                    StringComparison.Ordinal
                                                ))

                                        device.Push "\u0010"

                                        do!
                                            waitFor "modal scrim deletes Kitty placement" (fun () ->
                                                device.Output.Contains(
                                                    "\u001b_Ga=d,d=i,i=42,q=2\u001b\\",
                                                    StringComparison.Ordinal
                                                ))

                                        // Clicking outside the OmniPalette onto the dimmed left avatar stage (col 10, row 10) closes the modal!
                                        device.Push "\u001b[<0;10;10M\u001b[<0;10;10m"

                                        return!
                                            waitFor
                                                "clicking dimmed avatar stage closes modal and restores Kitty placement"
                                                (fun () ->
                                                    let lastTx =
                                                        device.Output.LastIndexOf(
                                                            "\u001b_Ga=T,f=100,i=42,p=1,c=59,r=37",
                                                            StringComparison.Ordinal
                                                        )

                                                    let lastDel =
                                                        device.Output.LastIndexOf(
                                                            "\u001b_Ga=d,d=i,i=42,q=2\u001b\\",
                                                            StringComparison.Ordinal
                                                        )

                                                    lastTx > lastDel)
                                    })
                    }
                testCaseTask
                    "Sixel terminal auto-selects 10x20 cell-pixel Sixel graphics and Render mode cycles Full Braille Sixel"
                <| fun () ->
                    task {
                        let autoPrefs =
                            { ClientPreferences.defaults with
                                avatar =
                                    Some
                                        { options with
                                            Display = AvatarDisplay.Auto } }

                        do!
                            withClientTerminal
                                (Some true)
                                (Some(10, 20))
                                ignore
                                autoPrefs
                                true
                                false
                                (fun device _ renderer _ _ ->
                                    task {
                                        device.Resize(136, 38)

                                        do!
                                            waitFor "auto Sixel 590x740 placement on Sixel terminal" (fun () ->
                                                renderer.Count > 0
                                                && renderer.Request.State.Mode = AvatarRenderMode.Sixel
                                                && renderer.Request.CellPixelWidth = 10
                                                && renderer.Request.CellPixelHeight = 20
                                                && device.Output.Contains(
                                                    "\u001bP0;1;0q\"1;1;590;740#",
                                                    StringComparison.Ordinal
                                                )
                                                && not (
                                                    device.Output.Contains("\u001b_Ga=T", StringComparison.Ordinal)
                                                ))

                                        // Slash menu /Render mode: Sixel -> Full (repaints character cells without Kitty APC)
                                        device.Push "/Render mode\r"

                                        do!
                                            waitFor "Sixel to Full repaints stage cells" (fun () ->
                                                renderer.Request.State.Mode = AvatarRenderMode.Full
                                                && device.Contains "AAAAAAAA"
                                                && not (
                                                    device.Output.Contains("\u001b_Ga=T", StringComparison.Ordinal)
                                                ))

                                        // Slash menu /Render mode: Full -> Braille
                                        device.Push "/Render mode\r"

                                        do!
                                            waitFor "Full to Braille" (fun () ->
                                                renderer.Request.State.Mode = AvatarRenderMode.Braille
                                                && device.Contains "⣿⣿⣿⣿")

                                        // Slash menu /Render mode: Braille -> Sixel
                                        device.Push "/Render mode\r"

                                        return!
                                            waitFor "Braille back to Sixel" (fun () ->
                                                renderer.Request.State.Mode = AvatarRenderMode.Sixel)
                                    })
                    }
                testCaseTask "visible stage control bar pills switch layouts and Full mode supports direct Type-to-Chat"
                <| fun () ->
                    task {
                        do!
                            withClientPreferences ClientPreferences.defaults true false (fun device _ renderer _ _ ->
                                task {
                                    device.Resize(136, 38)

                                    do!
                                        waitFor
                                            "initial Split LeftStage (59x37) with visible discoverable strip"
                                            (fun () ->
                                                renderer.Count > 0
                                                && renderer.Request.Columns = 59
                                                && renderer.Request.Rows = 37
                                                && device.Contains "Drag orbit"
                                                && device.Contains " Chars "
                                                && device.Contains " Split "
                                                && device.Contains "Message Galatea"
                                                && not (device.Contains "G A L A T E A"))

                                    // Rapidly clicking [ Chars ] pill twice within 450ms (col 46, row 38) advances two steps (Chars -> Braille -> Graphics) without dropping the second click
                                    device.Push "\u001b[<0;46;38M\u001b[<0;46;38m\u001b[<0;46;38M\u001b[<0;46;38m"

                                    do!
                                        waitFor
                                            "rapid double-click on mode pill advances two steps to Graphics"
                                            (fun () ->
                                                renderer.Request.State.Mode = AvatarRenderMode.Graphics
                                                && device.Contains " Graphics ")

                                    // Third click on [ Graphics ] pill (col 44, row 38) returns to Chars
                                    device.Push "\u001b[<0;44;38M\u001b[<0;44;38m"

                                    do!
                                        waitFor "third click on mode pill returns to Chars" (fun () ->
                                            renderer.Request.State.Mode = AvatarRenderMode.Full
                                            && device.Contains " Chars ")

                                    // Clicking visible [ Split ] pill (1-based SGR col 55, row 38) switches Split -> Cinema
                                    device.Push "\u001b[<0;55;38M\u001b[<0;55;38m"

                                    do!
                                        waitFor "Cinema TopCameo stage (136x25) with [ Cinema ] pill" (fun () ->
                                            renderer.Request.Columns = 136
                                            && renderer.Request.Rows = 25
                                            && device.Contains " Cinema "
                                            && device.Contains "Message Galatea")

                                    // Clicking visible [ Cinema ] pill (1-based SGR col 131, row 26) switches Cinema -> Full
                                    device.Push "\u001b[<0;131;26M\u001b[<0;131;26m"

                                    do!
                                        waitFor "Full immersive stage (136x37) with Type-to-Chat prompt" (fun () ->
                                            renderer.Request.Columns = 136
                                            && renderer.Request.Rows = 37
                                            && device.Contains " Full "
                                            && device.Contains "Type anywhere or click here")

                                    // Pressing Enter in Full stage opens empty composer; Esc collapses it back to Full without exiting app
                                    device.Push "\r"

                                    do!
                                        waitFor "Enter opens Full-mode composer" (fun () ->
                                            renderer.Request.Rows = 25 && device.Contains "Message Galatea")

                                    device.Push "\u001b"

                                    do!
                                        waitFor
                                            "Esc on empty Full composer collapses back to Full stage without quitting"
                                            (fun () ->
                                                renderer.Request.Columns = 136
                                                && renderer.Request.Rows = 37
                                                && device.Contains " Full ")

                                    // Typing directly in Full stage opens compact bottom composer with the typed text intact
                                    device.Push "hello from full stage"

                                    do!
                                        waitFor "direct Type-to-Chat opens bottom composer in Full mode" (fun () ->
                                            renderer.Request.Columns = 136
                                            && renderer.Request.Rows = 25
                                            && device.Contains "hello from full stage")

                                    // Submitting with Enter sends message and automatically collapses back to Full 136x37 stage
                                    device.Push "\r"

                                    do!
                                        waitFor "submitting message returns automatically to Full stage" (fun () ->
                                            renderer.Request.Columns = 136
                                            && renderer.Request.Rows = 37
                                            && device.Contains " Full ")

                                    // Pressing Esc from Full stage returns to Split workspace
                                    device.Push "\u001b"

                                    return!
                                        waitFor "Esc exits Full stage back to Split" (fun () ->
                                            renderer.Request.Columns = 59
                                            && renderer.Request.Rows = 37
                                            && device.Contains " Split "
                                            && device.Contains "Message Galatea")
                                })
                    }
                testCaseTask "frame metrics count written avatar frames and omit hidden or repeated frames"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let path = Path.Combine(root, "metrics.json")
                                    use cells = new CellFrame(1, 1)
                                    let now = Stopwatch.GetTimestamp()

                                    let frame =
                                        { Request =
                                            { State = Scene.initial
                                              Columns = 1
                                              Rows = 1
                                              CellPixelWidth = 8
                                              CellPixelHeight = 16
                                              Animating = true
                                              InputChangedAt = now }
                                          Cells = cells
                                          RenderMilliseconds = 2.
                                          Sequence = 1L
                                          CapturedAt = now
                                          CompletedAt = now
                                          CaptureMilliseconds = 0.1 }

                                    let timing =
                                        { StartedAt = now
                                          ComposedAt = now
                                          WrittenAt = now
                                          OutputCharacters = 10 }

                                    do
                                        use metrics = new FrameMeasurements(path)
                                        metrics.Select frame
                                        metrics.Observe timing
                                        metrics.Observe timing
                                        metrics.Select { frame with Sequence = 2L }
                                        metrics.Clear()
                                        metrics.Observe timing
                                        metrics.Select { frame with Sequence = 3L }
                                        metrics.Observe { timing with OutputCharacters = 0 }

                                        metrics.Observe
                                            { timing with
                                                WrittenAt = now + Stopwatch.Frequency / 10L }

                                    use document = JsonDocument.Parse(File.ReadAllText path)

                                    Expect.equal
                                        (document.RootElement.GetProperty("completedFrames").GetInt32())
                                        2
                                        "only newly written visible frames counted"

                                    Expect.equal
                                        (document.RootElement.GetProperty("writtenFramesPerSecond").GetDouble())
                                        10.
                                        "frame rate measures distinct completed writes"

                                    let interval =
                                        document.RootElement.GetProperty("metrics").EnumerateArray()
                                        |> Seq.find (fun metric ->
                                            metric.GetProperty("name").GetString() = "writtenFrameInterval")

                                    Expect.equal
                                        (interval.GetProperty("samples").GetInt32())
                                        1
                                        "the first frame has no interval"

                                    return
                                        Expect.equal
                                            (interval.GetProperty("p99Ms").GetDouble())
                                            100.
                                            "write interval uses monotonic time"
                                })

                    }
                testCaseTask "cancellation during layout does not turn focus notification into failure"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let device = TestTerminalDevice(100, 45)
                                    use peer = new ClientConnectionFixture()
                                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                                    let mutable prepared = false

                                    let attach (ui: UiApp) =
                                        ui.BeforeFrame <-
                                            fun () ->
                                                prepared <- true
                                                cancellation.Cancel()

                                    do!
                                        (TerminalClient.runWithAvatar
                                            (fun _ _ -> failtest "disabled avatar must not initialize")
                                            device
                                            attach
                                            (fun _ -> Ok())
                                            None
                                            root
                                            "main"
                                            peer.Connection
                                            cancellation.Token)
                                            .WaitAsync(TimeSpan.FromSeconds 5.)


                                    return
                                        Expect.isTrue
                                            prepared
                                            "cancellation occurred inside layout before focus notification"
                                })

                    }
                testCaseTask "anime material profile extensions and runtime font calibration validate strictly"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let modelPath = Path.Combine(root, "fixture.pmx")
                                    writePmx modelPath [ 3 ] [] None
                                    let loaded = Model.load modelPath
                                    let digest = loaded.SourceSha256.Value

                                    // Minimal 1x1 BMP for normalMap and sdfMap tests.
                                    let bmpPath = Path.Combine(root, "map.bmp")

                                    do
                                        use output = File.Create bmpPath
                                        use writer = new BinaryWriter(output)
                                        writer.Write([| byte 'B'; byte 'M' |])
                                        writer.Write 58
                                        writer.Write 0
                                        writer.Write 54
                                        writer.Write 40
                                        writer.Write 1
                                        writer.Write 1
                                        writer.Write 1s
                                        writer.Write 24s

                                        for v in [ 0; 4; 0; 0; 0; 0 ] do
                                            writer.Write v

                                        writer.Write([| 255uy; 128uy; 128uy; 0uy |])

                                    let profilePath = Path.Combine(root, "anime.json")

                                    let validJson =
                                        JsonSerializer.Serialize
                                            {| model = loaded.Name
                                               modelSha256 = digest
                                               lighting =
                                                {| direction = [| -0.3f; 0.5f; -0.8f |]
                                                   key = 1.1f
                                                   fill = 0.3f
                                                   rim = 0.1f
                                                   shadow = 0.6f
                                                   exposure = 1.f
                                                   ao = 0.4f
                                                   bloom = 0.25f
                                                   hairShadow = 0.35f |}
                                               materials =
                                                [| {| index = 0
                                                      name = "material"
                                                      role = "face"
                                                      normalMap = "map.bmp"
                                                      normalStrength = 0.8f
                                                      sdfMap = "map.bmp"
                                                      normalSmooth = 0.6f
                                                      selfShadow = 0.2f
                                                      subsurface = 0.35f
                                                      subsurfaceColor = [| 0.95f; 0.32f; 0.26f |]
                                                      sheen = 0.15f
                                                      sheenColor = [| 0.9f; 0.95f; 1.0f |]
                                                      hairSpecular = 0.7f
                                                      hairShift = 0.15f
                                                      irisDepth = 0.12f
                                                      outlineTint = 0.5f |} |] |}

                                    File.WriteAllText(profilePath, validJson)

                                    let parsed = MaterialProfile.load loaded (Some profilePath)

                                    Expect.equal parsed.Post [| 0.4f; 0.25f; 0.35f; 0.f |] "post-processing parsed"
                                    Expect.isTrue parsed.Materials[0].Normal.IsSome "normalMap loaded"
                                    Expect.isTrue parsed.Materials[0].Sdf.IsSome "sdfMap loaded"

                                    // Orphan normalStrength without normalMap must fail.
                                    let orphanNormal = validJson.Replace("\"normalMap\":\"map.bmp\",", "")
                                    File.WriteAllText(profilePath, orphanNormal)

                                    Expect.throws
                                        (fun () -> MaterialProfile.load loaded (Some profilePath) |> ignore)
                                        "normalStrength requires normalMap"

                                    // Runtime font calibration check when a host TTF is available.
                                    let defaultAtlas =
                                        Path.Combine(
                                            Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../..")),
                                            "src/Galatea.App/Avatar/Assets/shaders/glyphs.bin"
                                        )

                                    Expect.throws
                                        (fun () -> FontAtlas.loadBytes defaultAtlas (Some "relative.ttf") |> ignore)
                                        "relative font path rejected"

                                    let candidateDirs =
                                        [ "/usr/share/fonts"; "/System/Library/Fonts"; "C:\\Windows\\Fonts" ]

                                    let hostTtf =
                                        candidateDirs
                                        |> List.filter Directory.Exists
                                        |> Seq.collect (fun dir ->
                                            Directory.EnumerateFiles(dir, "*.ttf", SearchOption.AllDirectories))
                                        |> Seq.tryFind (fun f ->
                                            let fi = FileInfo f

                                            if fi.Length <= 1024L || fi.Length >= 32L * 1024L * 1024L then
                                                false
                                            else
                                                use tf = SkiaSharp.SKTypeface.FromFile f

                                                not (isNull tf)
                                                && (use fn = new SkiaSharp.SKFont(tf, 16.f)
                                                    fn.ContainsGlyph(int 'A')))

                                    match hostTtf with
                                    | Some ttf ->
                                        let baselineGlyphs = GlyphAtlas.read defaultAtlas
                                        let bytes = FontAtlas.loadBytes defaultAtlas (Some ttf)
                                        let glyphs = GlyphAtlas.decode bytes
                                        Expect.equal glyphs[0].Codepoint 32 "calibrated atlas starts at U+0020 space"

                                        Expect.isTrue
                                            (glyphs.Length >= 2 && glyphs.Length <= baselineGlyphs.Length)
                                            "calibrated atlas includes only supported font glyphs without .notdef fallbacks"
                                    | None -> ()
                                })
                    }
                testCaseTask
                    "topological studio optics infer roles without name heuristics and VMD plus cross-joints evaluate cleanly"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    // 1. Topological Studio inference on unnamed materials ("m0".."m5") of a humanoid rig.
                                    let bones =
                                        [| bone "下半身" (Vector3(0.f, 8.f, 0.f)) -1
                                           bone "上半身" (Vector3(0.f, 10.f, 0.f)) 0
                                           bone "頭" (Vector3(0.f, 13.5f, 0.f)) 1
                                           bone "左目" (Vector3(0.32f, 14.2f, -0.55f)) 2
                                           bone "右目" (Vector3(-0.32f, 14.2f, -0.55f)) 2
                                           bone "前髪" (Vector3(0.f, 14.9f, -0.45f)) 2 |]

                                    let hairRb: RigidBody =
                                        { Name = "hair"
                                          Bone = 5
                                          Group = 2uy
                                          CollisionMask = 0xFFFFus
                                          Shape = 0uy
                                          Size = Vector3(0.15f, 0.15f, 0.15f)
                                          Position = Vector3(0.f, 14.6f, -0.5f)
                                          Rotation = Vector3.Zero
                                          Mass = 1.f
                                          LinearDamping = 0.5f
                                          AngularDamping = 0.5f
                                          Mode = 1uy }

                                    let mkQuad boneIdx (yLo: float32) (yHi: float32) (zLo: float32) (zHi: float32) =
                                        [| for x, y, z in
                                               [ -0.35f, yLo, zLo; -0.35f, yHi, zHi; 0.35f, yHi, zHi; 0.35f, yLo, zLo ] ->
                                               { Position = Vector3(x, y, z)
                                                 Normal = -Vector3.UnitZ
                                                 UV = Vector2(0.5f, 0.5f)
                                                 Bones = [| boneIdx |]
                                                 Weights = [| 1.f |]
                                                 Sdef = None
                                                 EdgeScale = 1.f } |]

                                    let eyeVerts = mkQuad 3 14.08f 14.32f -0.62f -0.60f
                                    let hairVerts = mkQuad 5 13.8f 15.3f -0.70f 0.45f
                                    let browVerts = mkQuad 2 14.36f 14.48f -0.64f -0.62f
                                    let faceVerts = mkQuad 2 13.4f 14.6f -0.58f -0.10f
                                    let skinVerts = mkQuad 1 10.2f 12.8f -0.35f 0.15f
                                    let clothVerts = mkQuad 0 5.0f 9.8f -0.45f 0.35f

                                    let allVerts =
                                        Array.concat
                                            [ eyeVerts; hairVerts; browVerts; faceVerts; skinVerts; clothVerts ]

                                    let quadIdx baseV =
                                        [| baseV; baseV + 1; baseV + 2; baseV; baseV + 2; baseV + 3 |]

                                    let eyeIndices = Array.concat (List.replicate 6 (quadIdx 0))

                                    let allIndices =
                                        Array.concat
                                            [ eyeIndices; quadIdx 4; quadIdx 8; quadIdx 12; quadIdx 16; quadIdx 20 ]

                                    let mkMat name (diffuse: Vector4) first count =
                                        { Name = name
                                          Diffuse = diffuse
                                          Texture = -1
                                          Specular = Vector3.Zero
                                          Shininess = 5.f
                                          Ambient = Vector3.Zero
                                          SphereTexture = -1
                                          SphereMode = 0
                                          ToonTexture = -1
                                          First = first
                                          Count = count
                                          DoubleSided = false
                                          EdgeEnabled = true
                                          EdgeSize = 1.f
                                          EdgeColor = Vector4(0.1f, 0.1f, 0.1f, 1.f) }

                                    let humanoid: Model =
                                        { model with
                                            Name = "humanoid-topo"
                                            SourceSha256 = Some(String.replicate 64 "F")
                                            Bones = bones
                                            Vertices = allVerts
                                            Indices = allIndices
                                            Materials =
                                                [| mkMat "m0" (Vector4(0.15f, 0.65f, 0.88f, 1.f)) 0 36
                                                   mkMat "m1" (Vector4(0.18f, 0.78f, 0.76f, 1.f)) 36 6
                                                   mkMat "m2" (Vector4(0.12f, 0.14f, 0.18f, 1.f)) 42 6
                                                   mkMat "m3" (Vector4(0.96f, 0.84f, 0.79f, 1.f)) 48 6
                                                   mkMat "m4" (Vector4(0.95f, 0.82f, 0.77f, 1.f)) 54 6
                                                   mkMat "m5" (Vector4(0.22f, 0.26f, 0.36f, 1.f)) 60 6 |]
                                            Morphs =
                                                [| Morph.vertex
                                                       "blink"
                                                       [| 8, Vector3(0.f, -0.04f, 0.f); 9, Vector3(0.f, -0.04f, 0.f) |] |]
                                            RigidBodies = [| hairRb |]
                                            Joints = [||]
                                            Height = 15.8f }

                                    let inferred = MaterialProfile.load humanoid None
                                    Expect.equal inferred.Materials.Length 6 "all humanoid materials classified"
                                    Expect.equal inferred.Materials[0].Role MaterialProfile.Role.Eye "eye inferred"
                                    Expect.isGreaterThan inferred.Materials[0].Anime[3] 0.1f "iris parallax enabled"
                                    Expect.equal inferred.Materials[1].Role MaterialProfile.Role.Hair "hair inferred"
                                    Expect.isGreaterThan inferred.Materials[1].Anime[12] 0.5f "Kajiya-Kay enabled"

                                    Expect.isGreaterThan
                                        inferred.Materials[2].SeeThrough
                                        0.2f
                                        "brow seeThrough enabled"

                                    Expect.equal inferred.Materials[3].Role MaterialProfile.Role.Face "face inferred"

                                    Expect.isGreaterThan
                                        inferred.Materials[3].Anime[0]
                                        0.8f
                                        "face normalSmooth enabled"

                                    Expect.equal
                                        inferred.Materials[4].Role
                                        MaterialProfile.Role.Skin
                                        "body skin inferred"

                                    Expect.equal inferred.Materials[5].Role MaterialProfile.Role.Cloth "cloth inferred"
                                    Expect.isGreaterThan inferred.Materials[5].Anime[8] 0.2f "cloth sheen enabled"

                                    let seeThroughPath = Path.Combine(root, "seethrough.json")

                                    let profileWithSeeThrough (rawVal: string) =
                                        sprintf
                                            """{"model":"fixture","modelSha256":"%s","lighting":{"direction":[0,0,-1],"key":1,"fill":0.2,"rim":0,"shadow":0,"exposure":1},"materials":[{"index":0,"name":"material","role":"generic","seeThrough":%s}]}"""
                                            (String.replicate 64 "D")
                                            rawVal

                                    let singleModel =
                                        { model with
                                            Name = "fixture"
                                            SourceSha256 = Some(String.replicate 64 "D")
                                            Materials = [| mkMat "material" Vector4.One 0 3 |] }

                                    File.WriteAllText(seeThroughPath, profileWithSeeThrough "true")

                                    let parsedBool = MaterialProfile.load singleModel (Some seeThroughPath)

                                    Expect.isGreaterThan parsedBool.Materials[0].SeeThrough 0.2f "bool seeThrough"

                                    File.WriteAllText(seeThroughPath, profileWithSeeThrough "0.42")

                                    let parsedNum = MaterialProfile.load singleModel (Some seeThroughPath)

                                    Expect.floatClose
                                        Accuracy.medium
                                        (float parsedNum.Materials[0].SeeThrough)
                                        0.42
                                        "numeric seeThrough"

                                    File.WriteAllText(seeThroughPath, profileWithSeeThrough "1.5")

                                    Expect.throws
                                        (fun () -> MaterialProfile.load singleModel (Some seeThroughPath) |> ignore)
                                        "out-of-range seeThrough rejected"

                                    // 2. Horizontal skirt cross-joint (横ジョイント) bounds lateral pleat separation.
                                    let skirtBones =
                                        [| bone "腰" (Vector3(0.f, 8.f, 0.f)) -1
                                           bone "裙L" (Vector3(-0.25f, 8.f, 0.f)) 0
                                           bone "裙R" (Vector3(0.25f, 8.f, 0.f)) 0 |]

                                    let rbHip: RigidBody =
                                        { hairRb with
                                            Bone = 0
                                            Mode = 0uy
                                            Position = Vector3(0.f, 8.f, 0.f) }

                                    let rbL =
                                        { hairRb with
                                            Bone = 1
                                            Mode = 1uy
                                            Position = Vector3(-0.25f, 7.5f, 0.f) }

                                    let rbR =
                                        { hairRb with
                                            Bone = 2
                                            Mode = 1uy
                                            Position = Vector3(0.25f, 7.5f, 0.f) }

                                    let vertJoint targetRb : RigidJoint =
                                        { Name = "vert"
                                          BodyA = 0
                                          BodyB = targetRb
                                          Position = Vector3.Zero
                                          Rotation = Vector3.Zero
                                          RotationMin = Vector3(-0.7f, -0.7f, -0.7f)
                                          RotationMax = Vector3(0.7f, 0.7f, 0.7f)
                                          SpringRotation = Vector3(6.f, 6.f, 6.f) }

                                    let horizJoint: RigidJoint =
                                        { Name = "horiz"
                                          BodyA = 1
                                          BodyB = 2
                                          Position = Vector3.Zero
                                          Rotation = Vector3.Zero
                                          RotationMin = Vector3(-0.1f, -0.1f, -0.1f)
                                          RotationMax = Vector3(0.1f, 0.1f, 0.1f)
                                          SpringRotation = Vector3(20.f, 20.f, 20.f) }

                                    let skirtProfile: SecondaryMotion.Profile =
                                        { Springs =
                                            [| { Bone = 1
                                                 Tip = Vector3(0.f, -1.f, 0.f)
                                                 Stiffness = 5.f
                                                 Damping = 4.f
                                                 Gravity = Vector3(-6.f, -2.f, 0.f)
                                                 Radius = 0.04f
                                                 MaxAngle = 0.9f }
                                               { Bone = 2
                                                 Tip = Vector3(0.f, -1.f, 0.f)
                                                 Stiffness = 5.f
                                                 Damping = 4.f
                                                 Gravity = Vector3(6.f, -2.f, 0.f)
                                                 Radius = 0.04f
                                                 MaxAngle = 0.9f } |]
                                          Colliders = [||]
                                          ExplicitJson = false }

                                    let runSkirt joints =
                                        let m =
                                            { model with
                                                Bones = skirtBones
                                                RigidBodies = [| rbHip; rbL; rbR |]
                                                Joints = joints
                                                Height = 10.f }

                                        let eval = Animator.Evaluator(m, motion = skirtProfile)

                                        for step in 0..60 do
                                            eval.Evaluate
                                                { Scene.initial with
                                                    Time = float step / 60. }
                                            |> ignore

                                        let finalPose = eval.Evaluate { Scene.initial with Time = 1. }
                                        let tipL = Vector3.Transform(Vector3(-0.25f, 7.f, 0.f), finalPose.Matrices[1])
                                        let tipR = Vector3.Transform(Vector3(0.25f, 7.f, 0.f), finalPose.Matrices[2])
                                        Vector3.Distance(tipL, tipR)

                                    let uncoupledDist = runSkirt [| vertJoint 1; vertJoint 2 |]
                                    let coupledDist = runSkirt [| horizJoint; vertJoint 1; vertJoint 2 |]
                                    Expect.isLessThan coupledDist uncoupledDist "cross-joint restrains lateral tearing"

                                    Expect.isLessThanOrEqual
                                        coupledDist
                                        0.56f
                                        "bounded within ~1.10x rest pleat spacing"

                                    // 3. Binary VMD v2 Shift-JIS bone + Morph tracks with cubic Bezier easing.
                                    let sjis =
                                        Text.Encoding.RegisterProvider(Text.CodePagesEncodingProvider.Instance)
                                        Text.Encoding.GetEncoding 932

                                    let writeFixedSjis (w: BinaryWriter) width (text: string) =
                                        let raw = sjis.GetBytes text
                                        let buf = Array.zeroCreate<byte> width
                                        Array.Copy(raw, 0, buf, 0, min width raw.Length)
                                        w.Write buf

                                    let vmdPath = Path.Combine(root, "dance.vmd")

                                    do
                                        use fs = File.Create vmdPath
                                        use bw = new BinaryWriter(fs)
                                        let hdr = Array.zeroCreate<byte> 30
                                        let magicBytes = Text.Encoding.ASCII.GetBytes "Vocaloid Motion Data 0002"
                                        Array.Copy(magicBytes, hdr, magicBytes.Length)
                                        bw.Write hdr
                                        writeFixedSjis bw 20 "初音ミク"
                                        bw.Write 2

                                        let writeBoneKey
                                            name
                                            (frame: int)
                                            (pos: Vector3)
                                            (rot: Quaternion)
                                            (x1: byte)
                                            (y1: byte)
                                            (x2: byte)
                                            (y2: byte)
                                            =
                                            writeFixedSjis bw 15 name
                                            bw.Write frame
                                            bw.Write pos.X
                                            bw.Write pos.Y
                                            bw.Write pos.Z
                                            bw.Write rot.X
                                            bw.Write rot.Y
                                            bw.Write rot.Z
                                            bw.Write rot.W
                                            let interp = Array.create 64 20uy

                                            for c in 0..3 do
                                                interp[c] <- x1
                                                interp[4 + c] <- y1
                                                interp[8 + c] <- x2
                                                interp[12 + c] <- y2

                                            bw.Write interp

                                        let qEnd = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.8f)
                                        writeBoneKey "頭" 0 Vector3.Zero Quaternion.Identity 20uy 20uy 107uy 107uy
                                        writeBoneKey "頭" 30 (Vector3(1.f, 0.f, 0.f)) qEnd 110uy 5uy 15uy 122uy
                                        bw.Write 2
                                        writeFixedSjis bw 15 "blink"
                                        bw.Write 0
                                        bw.Write 0.f
                                        writeFixedSjis bw 15 "blink"
                                        bw.Write 30
                                        bw.Write 0.9f

                                    let clip = Vmd.load humanoid vmdPath
                                    Expect.equal clip.MaxFrame 30 "30-frame 1-second clip"
                                    Expect.equal clip.BoneTracks.Length 1 "bound head bone track"
                                    Expect.equal clip.MorphTracks.Length 1 "bound blink morph track"

                                    let vmdEval = Animator.Evaluator(humanoid, vmd = clip)
                                    let headRest = Vector3(0.f, 13.5f, 0.f)
                                    let pQuarter = vmdEval.Evaluate { Scene.initial with Time = 0.25 }
                                    let headQuarterX = Vector3.Transform(headRest, pQuarter.Matrices[2]).X
                                    let blinkQuarter = pQuarter.MorphWeights[0]
                                    let pThreeQ = vmdEval.Evaluate { Scene.initial with Time = 0.75 }
                                    let headThreeQX = Vector3.Transform(headRest, pThreeQ.Matrices[2]).X
                                    Expect.isLessThan headQuarterX 0.16f "cubic Bezier ease-in at 25%"
                                    Expect.isGreaterThan headThreeQX 0.84f "cubic Bezier ease-out at 75%"

                                    Expect.floatClose
                                        Accuracy.medium
                                        (float blinkQuarter)
                                        0.225
                                        "linear VMD morph weight"

                                    let pLooped = vmdEval.Evaluate { Scene.initial with Time = 1.25 }
                                    let headLoopedX = Vector3.Transform(headRest, pLooped.Matrices[2]).X

                                    Expect.floatClose
                                        Accuracy.medium
                                        (float headLoopedX)
                                        (float headQuarterX)
                                        "30 FPS VMD clip loops cleanly"

                                    let badVmd = Path.Combine(root, "bad.vmd")
                                    File.WriteAllBytes(badVmd, Array.create 48 65uy)

                                    return
                                        Expect.throws
                                            (fun () -> Vmd.load humanoid badVmd |> ignore)
                                            "invalid VMD magic rejected"
                                })
                    }
                testCaseTask "TUI Avatar settings enable, switch layout and display live, and reload model and motion"
                <| fun () ->
                    task {
                        return!
                            temporary (fun root ->
                                task {
                                    let prefPath = Path.Combine(root, "tui.json")
                                    let assets = Directory.CreateDirectory(Path.Combine(root, "assets")).FullName
                                    let profiles = Directory.CreateDirectory(Path.Combine(assets, "profiles")).FullName
                                    let motion = Path.Combine(profiles, "motion.json")
                                    let modelA = Path.Combine(assets, "model-a.pmx")
                                    let modelB = Path.Combine(assets, "model-b.pmx")
                                    writePmxFixture [ 0 ] None modelA [ 3 ] [] []
                                    writePmxFixture [ 0 ] None modelB [ 3 ] [] []
                                    let model = Model.load modelA

                                    File.WriteAllText(
                                        motion,
                                        JsonSerializer.Serialize
                                            {| modelSha256 = model.SourceSha256.Value
                                               springs = Array.empty<int>
                                               colliders = Array.empty<int> |}
                                    )

                                    let presentation = TestPresentation(width = 80, height = 24)
                                    let device = presentation.Device
                                    let createdRenderers = ConcurrentQueue<AvatarOptions * FakeRenderer>()
                                    let mutable failModelA = false
                                    File.WriteAllText(prefPath, "{broken")

                                    let created index = createdRenderers.ToArray()[index]

                                    let factory (config: AvatarOptions) invalidate =
                                        if Volatile.Read(&failModelA) && config.Model = modelA then
                                            invalidOp "missing fixture model"

                                        let loaded = Model.load config.Model

                                        config.Motion |> Option.iter (SecondaryMotion.load loaded >> ignore)

                                        let disposeFailure =
                                            if config.Model = modelB && createdRenderers.Count = 3 then
                                                Some "fixture cleanup failure"
                                            else
                                                None

                                        let renderer = new FakeRenderer(?disposeFailure = disposeFailure)
                                        createdRenderers.Enqueue(config, renderer)
                                        new AvatarView(config, renderer, invalidate)

                                    use peer = new ClientConnectionFixture()
                                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 20.)

                                    let running =
                                        TerminalClient.runWithAvatar
                                            factory
                                            device
                                            presentation.Attach
                                            (fun _ -> Ok())
                                            (Some prefPath)
                                            root
                                            "main"
                                            peer.Connection
                                            cancellation.Token

                                    let button control =
                                        PanelControlKey.button PanelKind.PathPicker control

                                    let tree = PathPicker.listKey.terminalKey
                                    let pathEntry = PanelControlKey.entry PanelKind.PathPicker PanelField.PathFilter

                                    let avatarList =
                                        PanelControlKey.list PanelKind.Settings PanelListSlot.SettingsFields

                                    let enterSettingsList () =
                                        presentation.WaitForFocusedMetric(avatarList, cancellation.Token)

                                    let shown value =
                                        presentation.WaitFor(value, cancellation.Token)

                                    let click key =
                                        task {
                                            let! bounds = presentation.WaitForBounds(key, cancellation.Token)
                                            let x, y = bounds.X + 1, bounds.Y + 1
                                            presentation.Push(sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x y x y)
                                        }

                                    let pickerRow name =
                                        waitFor name (fun () ->
                                            presentation.FocusedListItem
                                            |> Option.exists (fun item ->
                                                item.Contains(name, StringComparison.Ordinal)))

                                    let directPath extension path =
                                        task {
                                            do! shown ("Files · " + extension)
                                            do! click pathEntry
                                            do! presentation.WaitForFocusedMetric(pathEntry, cancellation.Token)
                                            presentation.Push("\u001b[200~" + path + "\u001b[201~\r")
                                        }

                                    do!
                                        Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    do!
                                                        waitFor "client composer" (fun () ->
                                                            presentation.ScreenContains "Message Galatea"
                                                            && presentation.ScreenContains
                                                                "Interface preferences were not loaded")

                                                    Expect.equal
                                                        createdRenderers.Count
                                                        0
                                                        "no renderer created before configuration"

                                                    presentation.Push "/Avatar\r"
                                                    do! shown "Disabled · Press Enter on Model"

                                                    do! enterSettingsList ()

                                                    presentation.Push "\r"
                                                    do! shown "Choose Model"
                                                    do! presentation.WaitForFocusedMetric(tree, cancellation.Token)
                                                    do! pickerRow "assets/"
                                                    presentation.Push "\u001b[C"
                                                    do! shown "model-a.pmx"
                                                    do! click (button PanelButton.PathExpand)
                                                    do! presentation.WaitForAbsent("model-a.pmx", cancellation.Token)
                                                    do! click (button PanelButton.PathActivate)
                                                    do! shown "model-a.pmx"
                                                    do! click (button PanelButton.PathBack)
                                                    do! presentation.WaitForAbsent("model-a.pmx", cancellation.Token)
                                                    do! click (button PanelButton.PathForward)
                                                    do! shown "model-a.pmx"
                                                    do! presentation.WaitForFocusedMetric(tree, cancellation.Token)
                                                    presentation.Push "\u001b[1;3D"
                                                    do! presentation.WaitForAbsent("model-a.pmx", cancellation.Token)
                                                    presentation.Push "\u001b[1;3C"
                                                    do! shown "model-a.pmx"
                                                    do! presentation.WaitForFocusedMetric(tree, cancellation.Token)
                                                    do! pickerRow "profiles/"
                                                    presentation.Push "\u001b[B"
                                                    do! pickerRow "model-a.pmx"
                                                    presentation.Push "\r"

                                                    do!
                                                        waitFor "avatar enabled" (fun () ->
                                                            createdRenderers.Count = 1
                                                            && presentation.ScreenContains
                                                                "Active · Characters · model-a.pmx")

                                                    let savedA =
                                                        ClientPreferences.load prefPath |> Result.defaultWith failtest

                                                    Expect.equal
                                                        (savedA.avatar |> Option.map _.Model)
                                                        (Some modelA)
                                                        "tui.json written on disk"

                                                    Expect.isFalse
                                                        (presentation.ScreenContains
                                                            "Interface preferences were not loaded")
                                                        "saving clears the startup error"

                                                    presentation.Resize(120, 40)

                                                    do!
                                                        presentation.WaitForFocusedMetric(
                                                            avatarList,
                                                            cancellation.Token
                                                        )

                                                    presentation.Push "\u001b[B\u001b[B\u001b[B\r"
                                                    do! shown "Choose Motion"
                                                    do! directPath ".vmd, .json" motion

                                                    let savedAvatar () =
                                                        ClientPreferences.load prefPath
                                                        |> Result.defaultWith failtest
                                                        |> _.avatar

                                                    do!
                                                        waitFor "motion file reloaded" (fun () ->
                                                            createdRenderers.Count = 2
                                                            && (snd (created 0)).Disposed
                                                            && presentation.ScreenContains "Avatar · tui.json")

                                                    Expect.equal
                                                        (savedAvatar () |> Option.bind _.Motion)
                                                        (Some motion)
                                                        "motion path persisted"

                                                    Expect.equal
                                                        (fst (created 1)).Motion
                                                        (Some motion)
                                                        "motion path reaches the renderer"

                                                    do! pickerRow "Motion"
                                                    presentation.Push "\r"
                                                    do! shown "Choose Motion"
                                                    do! click (button PanelButton.PathClear)

                                                    do!
                                                        waitFor "cleared motion reloaded" (fun () ->
                                                            createdRenderers.Count = 3
                                                            && (snd (created 1)).Disposed
                                                            && presentation.ScreenContains "Avatar · tui.json")

                                                    Expect.isNone
                                                        (savedAvatar () |> Option.bind _.Motion)
                                                        "motion cleared on disk"

                                                    Expect.isNone
                                                        (fst (created 2)).Motion
                                                        "replacement renderer starts without motion"

                                                    do! pickerRow "Motion"
                                                    presentation.Push "\u001b"

                                                    do!
                                                        presentation.WaitForFocusedRegion(
                                                            "composer",
                                                            cancellation.Token
                                                        )

                                                    let liveRenderer = snd (created 2)

                                                    do!
                                                        waitFor "hot-enabled avatar renders frame" (fun () ->
                                                            liveRenderer.Count > 0
                                                            && presentation.ScreenContains "Drag orbit")

                                                    presentation.Push "/Avatar\r"
                                                    do! shown "Avatar · tui.json"
                                                    do! enterSettingsList ()
                                                    do! shown "Drag orbit"
                                                    presentation.Push "\u001b[B"
                                                    do! pickerRow "Display"
                                                    presentation.Push "\u001b[C"
                                                    do! shown "◂ chars ▸"
                                                    presentation.Push "\u001b[C"
                                                    do! shown "Active · Braille · model-a.pmx"

                                                    do!
                                                        waitFor
                                                            "Split stage renders Braille alongside Config"
                                                            (fun () ->
                                                                liveRenderer.Request.State.Mode = AvatarRenderMode.Braille
                                                                && presentation.ScreenContains "Drag orbit"
                                                                && presentation.ScreenContains "◂Config▸")

                                                    Expect.equal
                                                        (savedAvatar () |> Option.map _.Display)
                                                        (Some AvatarDisplay.Braille)
                                                        "display persisted"

                                                    presentation.Push "\r\u001b[B"
                                                    do! pickerRow "Layout"

                                                    Expect.isFalse
                                                        (presentation.ScreenContains "Edit · Display")
                                                        "Enter keeps Display in the list"

                                                    presentation.Push "\u001b[C"
                                                    do! shown "◂ cinema ▸"
                                                    do! presentation.WaitForAbsent("Drag orbit", cancellation.Token)

                                                    Expect.equal
                                                        (savedAvatar () |> Option.map _.Layout)
                                                        (Some AvatarStageMode.Cinema)
                                                        "layout persisted"

                                                    presentation.Push "\r"

                                                    Expect.isFalse
                                                        (presentation.ScreenContains "Edit · Layout")
                                                        "Enter keeps Layout in the list"

                                                    presentation.Push "\u001b"

                                                    do!
                                                        waitFor
                                                            "existing renderer receives Cinema and Braille"
                                                            (fun () ->
                                                                liveRenderer.Request.State.Mode = AvatarRenderMode.Braille
                                                                && liveRenderer.Request.Columns = 120
                                                                && presentation.ScreenContains " Cinema ")

                                                    Expect.equal
                                                        createdRenderers.Count
                                                        3
                                                        "Layout and Display reuse the renderer"

                                                    Expect.isFalse
                                                        liveRenderer.Disposed
                                                        "renderer stays alive after both edits"

                                                    presentation.Push "/Avatar\r"
                                                    do! shown "Active · Braille · model-a.pmx"
                                                    do! enterSettingsList ()
                                                    do! pickerRow "Model"
                                                    presentation.Push "\r"
                                                    do! shown "Choose Model"

                                                    do! directPath ".pmx" modelB

                                                    do!
                                                        waitFor
                                                            "replacement renderer created and previous renderer disposed"
                                                            (fun () ->
                                                                createdRenderers.Count = 4 && liveRenderer.Disposed)

                                                    Expect.equal
                                                        (fst (created 3)).Model
                                                        modelB
                                                        "replacement renderer loads new model"

                                                    Expect.equal
                                                        (fst (created 3)).Layout
                                                        AvatarStageMode.Cinema
                                                        "replacement renderer retains layout"

                                                    Expect.equal
                                                        (fst (created 3)).Display
                                                        AvatarDisplay.Braille
                                                        "replacement renderer retains display"

                                                    // Clear Model path -> disables avatar and disposes the renderer.
                                                    do!
                                                        presentation.WaitForNoBounds(
                                                            button PanelButton.PathClear,
                                                            cancellation.Token
                                                        )

                                                    presentation.Push "\r"

                                                    do!
                                                        waitFor "model picker for clearing" (fun () ->
                                                            presentation.ScreenContains "Choose Model")

                                                    do! click (button PanelButton.PathClear)

                                                    do!
                                                        shown
                                                            "Avatar renderer cleanup failed: fixture cleanup failure"

                                                    do! shown "Disabled · Press Enter on Model"

                                                    Expect.isTrue
                                                        (snd (created 3)).Disposed
                                                        "clearing disposes the renderer"

                                                    let cleared =
                                                        ClientPreferences.load prefPath |> Result.defaultWith failtest

                                                    Expect.isNone cleared.avatar "tui.json cleared on disable"

                                                    // Failure recovery: failing factory keeps saved model editable so user can fix and recover.
                                                    Volatile.Write(&failModelA, true)
                                                    presentation.Push "\r"

                                                    do!
                                                        waitFor "model picker for failure case" (fun () ->
                                                            presentation.ScreenContains "Choose Model")

                                                    do! directPath ".pmx" modelA

                                                    do!
                                                        waitFor
                                                            "init failure reported while Avatar stays visible"
                                                            (fun () ->
                                                                presentation.ScreenContains
                                                                    "Avatar disabled: missing fixture model"
                                                                && presentation.ScreenContains "Avatar · tui.json")

                                                    Volatile.Write(&failModelA, false)
                                                    presentation.Push "\r"

                                                    do!
                                                        waitFor "model picker for recovery" (fun () ->
                                                            presentation.ScreenContains "Choose Model")

                                                    do! directPath ".pmx" modelB

                                                    do!
                                                        waitFor "renderer recovered" (fun () ->
                                                            createdRenderers.Count = 5)
                                                })
                                            (fun () ->
                                                task {
                                                    cancellation.Cancel()
                                                    return! running.WaitAsync(TimeSpan.FromSeconds 5.)
                                                })

                                    return
                                        Expect.isTrue
                                            (createdRenderers |> Seq.forall (fun (_, r) -> r.Disposed))
                                            "every created renderer is disposed on shutdown"
                                })
                    } ] ]
