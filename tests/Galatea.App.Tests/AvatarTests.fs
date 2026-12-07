module Galatea.App.AvatarTests

open Galatea.App.AvatarDirectorFixture
open System
open System.Reflection.Metadata
open System.Reflection.PortableExecutable
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Numerics
open System.Runtime.InteropServices
open System.Runtime.CompilerServices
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

let internal graphicsText (frame: CellFrame) =
    match frame.TryGetGraphicsUtf8() with
    | ValueSome(struct (bytes, length)) -> Some(Encoding.ASCII.GetString(bytes, 0, length))
    | ValueNone -> None

let internal roundTripViewport columns rows viewport =
    use stream = new MemoryStream()

    WorkerProtocol.writeFrame stream viewport CancellationToken.None
    |> fun pending -> pending.GetAwaiter().GetResult()

    stream.Position <- 0L

    WorkerProtocol.read stream WorkerProtocol.maximumGraphicsFrameBytes CancellationToken.None (fun kind body ->
        Expect.equal stream.Position stream.Length "the declared length consumes exactly one message"
        WorkerProtocol.decodeFrameWithKind kind columns rows body)
    |> fun pending -> pending.GetAwaiter().GetResult()

let internal frameCells =
    function
    | RenderedViewport.Frame cells -> cells
    | RenderedViewport.Unavailable -> failtest "Expected a rendered viewport"

let internal roundTripFrame (frame: CellFrame) =
    roundTripViewport frame.Columns frame.Rows (RenderedViewport.Frame frame)
    |> frameCells

let private graphicsFixture columns rows format (text: string) =
    let buffer = System.Buffers.ArrayPool<byte>.Shared.Rent text.Length
    Text.Encoding.ASCII.GetBytes(text.AsSpan(), buffer.AsSpan()) |> ignore
    let frame = new CellFrame(columns, rows, graphicsFormat = format)
    frame.SetGraphicsUtf8(buffer, text.Length)
    frame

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

    let rgb = Array.zeroCreate<byte>(width * height * 3)
    let pal = Array.zeroCreate<byte>(256 * 3)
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
    {
        Model = Path.Combine(Path.GetTempPath(), "avatar-test.pmx")
        Display = (AvatarDisplay.Cell CellDisplay.Chars)
        Color = StageColor.Color
    }

let private model =
    let vertex position =
        {
            Position = position
            Normal = Vector3.UnitY
            UV = Vector2.Zero
            Bones = [| 0 |]
            Weights = [| 1.f |]
            Sdef = None
            EdgeScale = 1.f
        }

    {
        Name = "synthetic"
        SourceSha256 = None
        Vertices = [| vertex (Vector3(-2.f, 1.f, -1.f)); vertex (Vector3(2.f, 11.f, 3.f)) |]
        Indices = [||]
        Textures = [||]
        Materials = [||]
        Bones = [||]
        Morphs = [||]
        RigidBodies = [||]
        Joints = [||]
        Height = 10.f
    }

let private bone name position parent = Bone.simple name position parent

let private expressionModel =
    { model with
        Morphs = [| for name in [ "まばたき"; "笑い"; "にこり"; "わらい口"; "あ" ] -> Morph.vertex name [||] |]
    }

let private authoredMorph (source: Model) index =
    let clip: Vmd.Clip =
        {
            ModelName = source.Name
            MaxFrame = 0
            BoneTracks = [||]
            MorphTracks =
                [|
                    {
                        Morph = index
                        Keys = [| { Frame = 0; Weight = 1.f } |]
                    }
                |]
        }

    Animator.Evaluator(source, vmd = clip)

let private writePmxFixtureWithIk
    (sharedToons: int list)
    (sdef: Sdef option)
    (ikLimits: (Vector3 * Vector3) option)
    shareSphere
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
        writer.Write(if shareSphere then textureIndex else -1)
        writer.Write(if shareSphere then 1uy else 0uy)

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
    writer.Write(if ikLimits.IsSome then 32us else 0us)
    floats [ 0.f; 0.f; 0.f ]

    match ikLimits with
    | Some(lo, hi) ->
        writer.Write 0
        writer.Write 40
        writer.Write 0.5f
        writer.Write 1
        writer.Write 0
        writer.Write 1uy

        for value in [ lo; hi ] do
            floats [ value.X; value.Y; value.Z ]
    | None -> ()

    writer.Write morphEntries.Length

    for count in morphEntries do
        text "group"
        text ""
        writer.Write 0uy
        writer.Write 0uy
        writer.Write count
        writer.BaseStream.Seek(int64 count * 8L, SeekOrigin.Current) |> ignore

    writer.Write 0 // Display frames; also completes sparse Morph data.

let private writePmxFixture sharedToons sdef =
    writePmxFixtureWithIk sharedToons sdef None false

let private writePmxWithSdef = writePmxFixture []

let private writePmx path ranges morphs texture =
    writePmxWithSdef None path ranges morphs (Option.toList texture)

[<MethodImpl(MethodImplOptions.NoInlining)>]
let private loadWithLiveSpring path =
    let source = Model.load path

    let spring: SecondaryMotion.Spring =
        {
            Bone = 0
            Tip = Vector3.UnitX
            Stiffness = 4.f
            Damping = 3.f
            Gravity = Vector3(0.f, -2.f, 0.f)
            Radius = 0.04f
            MaxAngle = 0.6f
        }

    let motion: SecondaryMotion.Profile =
        {
            Springs = [| spring |]
            Colliders = [||]
            ExplicitJson = false
        }

    let evaluator = Animator.Evaluator(source, motion = motion)

    evaluator,
    [
        "model", WeakReference source
        "textures", WeakReference source.Textures
        "decoded RGBA", WeakReference source.Textures[0].Rgba
        "vertices", WeakReference source.Vertices
        "vertex weights", WeakReference source.Vertices[0].Weights
        "indices", WeakReference source.Indices
    ]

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
        member _.IsSoftware = false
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

                    graphicsFixture request.Columns request.Rows GraphicsFormat.KittyPng png
                elif request.State.Mode = AvatarRenderMode.Sixel then
                    let srcW, srcH =
                        GpuRaster.graphicsOutputSize
                            request.Columns
                            request.Rows
                            request.CellPixelWidth
                            request.CellPixelHeight

                    let samples = Array.create (srcW * srcH * 2) 0x00c8e063u

                    let struct (utf8Buf, utf8Len) =
                        lock gate (fun () ->
                            sixelEncoder.EncodeUtf8 Int32.MaxValue srcW srcH samples |> ValueOption.get)

                    let frame =
                        new CellFrame(request.Columns, request.Rows, graphicsFormat = GraphicsFormat.SixelDcs)

                    frame.SetGraphicsUtf8(utf8Buf, utf8Len)
                    frame
                else
                    new CellFrame(request.Columns, request.Rows)

            let data = frame.Buffer

            let glyph =
                if request.State.Mode = (AvatarRenderMode.Cell CellDisplay.Braille) then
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

            Task.FromResult(RenderedViewport.Frame frame)

        member _.Pan(_, _, dx, dy, state) =
            { state with
                Pan = state.Pan + Vector3(float32 dx, float32 dy, 0.f)
            }

        member this.CloseAsync _ =
            task { (this :> IDisposable).Dispose() }

    interface IDisposable with
        member _.Dispose() =
            Volatile.Write(&disposed, true)
            disposeFailure |> Option.iter invalidOp

let private runClientTerminal root path environment kitty sixel cellPixels attach enabled fail check =
    task {
        let device =
            TestTerminalDevice(100, 45, ?kitty = kitty, ?sixel = sixel, ?cellPixels = cellPixels, colorUpdates = true)

        for name, value in environment do
            device.Environment <- device.Environment.Add(name, value)

        let terminal = TestPresentation(device)
        attach terminal
        use renderer = new FakeRenderer(fail = fail)
        let mutable created = 0

        let factory config invalidate =
            created <- created + 1
            new AvatarView(config, renderer, invalidate)

        use peer = new ClientConnectionFixture()
        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 15.)

        let running =
            TestTerminalClient.runWithAvatar
                factory
                device
                terminal.Attachments
                (fun _ -> Ok())
                (Some path)
                root
                "main"
                peer.Connection
                cancellation.Token

        do!
            Galatea.TestSupport.withAsyncCleanup
                (fun () ->
                    task {
                        do! terminal.WaitFor("❯ ", cancellation.Token)
                        return! check device peer renderer (fun () -> created) cancellation.Token
                    })
                (fun () ->
                    task {
                        cancellation.Cancel()
                        return! running.WaitAsync(TimeSpan.FromSeconds 5.)
                    })

        if enabled then
            Expect.isTrue renderer.Disposed "worker joined before renderer disposal"
    }

let private withClientTerminalFull environment kitty sixel cellPixels attach preferences enabled fail check =
    Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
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
                    avatar = resolvedAvatar
                }
            |> Result.defaultWith failtest

            return! runClientTerminal root path environment kitty sixel cellPixels attach enabled fail check
        })

let private withClientTerminal sixel cellPixels attach preferences enabled fail check =
    task { return! withClientTerminalFull [] None sixel cellPixels attach preferences enabled fail check }

let private withClientAttached attach preferences enabled fail check =
    task { return! withClientTerminal None None attach preferences enabled fail check }

let private withClientPreferences preferences enabled fail check =
    task { return! withClientAttached ignore preferences enabled fail check }

let private withClient enabled fail check =
    task { return! withClientPreferences ClientPreferences.defaults enabled fail check }

let tests =
    testList
        "avatar"
        [
            testList
                "unit"
                [
                    testCaseTask "loaded PMX geometry and textures are collectible during secondary animation"
                    <| fun () ->
                        Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
                            task {
                                writeTransparentTga (Path.Combine(root, "transparent.tga"))
                                let path = Path.Combine(root, "fixture.pmx")
                                writePmx path [ 3 ] [] (Some "transparent.tga")
                                let evaluator, references = loadWithLiveSpring path
                                let rest = (evaluator.Evaluate Scene.initial).Matrices[0]

                                GC.Collect()
                                GC.WaitForPendingFinalizers()
                                GC.Collect()

                                for name, reference in references do
                                    Expect.isFalse reference.IsAlive (name + " is collectible")

                                let moved = (evaluator.Evaluate { Scene.initial with Time = 0.2 }).Matrices[0]
                                Expect.notEqual moved rest "the live solver advances after collection"
                            })

                    testCase "multiplicative material morphs interpolate diffuse and texture RGB independently"
                    <| fun () ->
                        let diffuse = Vector4(0.5f, 0.2f, 0.8f, 0.1f)
                        let texture = Vector4(0.5f, 0.8f, 0.2f, 0.9f)

                        Expect.equal
                            (GpuRaster.multiplyMorphRgb 0.f diffuse texture)
                            Vector3.One
                            "zero weight is neutral"

                        let half = GpuRaster.multiplyMorphRgb 0.5f diffuse texture
                        Expect.floatClose Accuracy.high (float half.X) 0.5625 "two independent half-weight factors"
                        Expect.floatClose Accuracy.medium (float half.Y) 0.54 "green factors interpolate separately"
                        Expect.floatClose Accuracy.medium (float half.Z) 0.54 "blue factors interpolate separately"

                        Expect.isLessThan
                            (Vector3.Distance(
                                GpuRaster.multiplyMorphRgb 1.f diffuse texture,
                                Vector3(0.25f, 0.16f, 0.16f)
                            ))
                            0.000001f
                            "full weight multiplies both factors"

                    testCase "a reverse-ordered 10000-bone chain evaluates parent first"
                    <| fun () ->
                        let last = 9999

                        let source =
                            { model with
                                Bones =
                                    Array.init (last + 1) (fun index ->
                                        bone
                                            ""
                                            (Vector3(float32 index, 0.f, 0.f))
                                            (if index = last then -1 else index + 1))
                            }

                        let pose = Animator.Evaluator(source).Evaluate Scene.initial
                        Expect.hasLength pose.Matrices (last + 1) "the whole hierarchy is evaluated"

                        Expect.equal
                            pose.Matrices[0]
                            Matrix4x4.Identity
                            "the deepest rest transform cancels its bind pose"

                    testCaseTask "material and secondary motion tryLoad reject missing and oversized JSON files"
                    <| fun () ->
                        Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
                            task {
                                let path = Path.Combine(root, "profile.json")
                                Expect.isError (MaterialProfile.tryLoad model (Some path)) "missing material profile"
                                Expect.isError (SecondaryMotion.tryLoad model path) "missing motion profile"

                                File.WriteAllText(path, String(' ', 128 * 1024 + 1))

                                match SecondaryMotion.tryLoad model path with
                                | Error detail -> Expect.stringContains detail "exceeds" "motion file size limit"
                                | Ok _ -> failtest "oversized motion profile loaded"

                                File.WriteAllText(path, String(' ', 1024 * 1024 + 1))

                                match MaterialProfile.tryLoad model (Some path) with
                                | Error detail -> Expect.stringContains detail "exceeds" "material file size limit"
                                | Ok _ -> failtest "oversized material profile loaded"
                            })

                    testCaseTask "external avatar profiles report missing fields without property lookup exceptions"
                    <| fun () ->
                        Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
                            task {
                                let path = Path.Combine(root, "profile.json")
                                let digest = String.replicate 64 "A"

                                let source =
                                    { model with
                                        SourceSha256 = Some digest
                                    }

                                File.WriteAllText(path, "{}")

                                let check result =
                                    match result with
                                    | Error detail ->
                                        Expect.stringContains detail "modelSha256" "the missing field is named"
                                    | Ok _ -> failtest "the invalid profile loaded"

                                check (MaterialProfile.tryLoad source (Some path))
                                check (SecondaryMotion.tryLoad source path)

                                File.WriteAllText(
                                    path,
                                    TestJson.text (
                                        TestJson.objectValue
                                            [
                                                "modelSha256", box (digest)
                                                "springs", box ([| (TestJson.objectValue [ "bone", box (0) ]) |])
                                                "colliders", box (([||]: obj array))
                                            ]
                                    )
                                )

                                Expect.isError
                                    (SecondaryMotion.tryLoad source path)
                                    "incomplete nested motion entries are rejected"

                                File.WriteAllText(
                                    path,
                                    TestJson.text (
                                        TestJson.objectValue
                                            [
                                                "model", box (source.Name)
                                                "modelSha256", box (digest)
                                                "lighting",
                                                box (
                                                    (TestJson.objectValue
                                                        [ "direction", box ([| "invalid"; "0"; "0" |]) ])
                                                )
                                                "materials", box (([||]: obj array))
                                            ]
                                    )
                                )

                                match MaterialProfile.tryLoad source (Some path) with
                                | Error detail ->
                                    Expect.stringContains detail "direction" "wrong primitive type names its field"
                                | Ok _ -> failtest "invalid lighting loaded"
                            })
                    testCaseTask "avatar orbit and pan consume the final release delta exactly once"
                    <| fun () ->
                        task {
                            use renderer = new FakeRenderer()
                            use view = new AvatarView(options, renderer, ignore)

                            let focus =
                                { new IFocusControl with
                                    member _.FocusNext() = ()
                                    member _.FocusPrevious() = ()
                                    member _.FocusVertical _ = ()
                                    member _.FocusHorizontal _ = ()
                                    member _.Focus _ = ()
                                }

                            for width, height in [ 40, 12; 24, 8 ] do
                                let actions = ResizeArray<ClientAction>()

                                let stage =
                                    view.RenderBackdrop(
                                        width,
                                        height,
                                        AvatarInteraction.initial,
                                        actions.Add,
                                        ignore,
                                        TerminalTheme.createForBackground None
                                    )

                                let bounds =
                                    { Rect.Empty with
                                        Width = width
                                        Height = height
                                    }

                                let bindings = Bindings(focus, bounds)
                                stage.Configure |> List.iter (fun configure -> configure bindings)

                                let start =
                                    {
                                        Column = 5
                                        Row = 3
                                        LocalColumn = 5
                                        LocalRow = 3
                                        Bounds = bounds
                                        Button = MouseButton.Left
                                        Modifiers = Modifiers.None
                                        ClickCount = 1
                                    }

                                let next =
                                    { start with
                                        Column = 7
                                        Row = 6
                                        LocalColumn = 7
                                        LocalRow = 6
                                    }

                                let orbit = (bindings.Drag.Value start).Value

                                let pan =
                                    (bindings.RightDrag.Value
                                        { start with
                                            Button = MouseButton.Right
                                        })
                                        .Value

                                let moved =
                                    { next with
                                        Column = 6
                                        LocalColumn = 6
                                    }

                                orbit.Move moved
                                orbit.Finish next
                                pan.Finish next

                                let stationary = (bindings.Drag.Value start).Value
                                stationary.Finish start

                                Expect.sequenceEqual
                                    actions
                                    [
                                        ClientAction.Avatar(AvatarAction.Drag(height, 1, 3))
                                        ClientAction.Avatar(AvatarAction.Drag(height, 1, 0))
                                        ClientAction.PanAvatar(width, height, 2, 3)
                                    ]
                                    "orbit and pan use the drawable rows"
                        }

                    testCase "overlay visibility preserves the draft and Escape restores the UI"
                    <| fun () ->
                        let apply action state =
                            ClientTransition.update 0L (ClientEvent.Act action) state

                        let hidden (state: ClientSnapshot) = state.interaction.avatar.Value.uiHidden

                        let initial =
                            ClientState.create (Path.GetTempPath()) "main"
                            |> QueryResponseFixtures.withPmx options
                            |> (apply (ClientAction.InsertComposerText "draft") >> fst)

                        let immersive, _ = apply (ClientAction.Avatar AvatarAction.ToggleUiOverlay) initial
                        Expect.isFalse (hidden initial) "the UI starts visible"
                        Expect.isTrue (hidden immersive) "the toggle hides the overlay"
                        Expect.equal immersive.focusOrigin.region FocusRegion.Avatar "the avatar owns immersive keys"

                        let restored, effects = apply ClientAction.Escape immersive
                        Expect.isFalse (hidden restored) "Escape reveals the UI"
                        Expect.isEmpty effects "restoring never interrupts the agent"
                        Expect.equal (ClientState.composerEditor restored).Text "draft" "restoring preserves the draft"

                        for action in
                            [
                                ClientAction.TypeComposerText " text"
                                ClientAction.PasteComposerText "mcMC"
                                ClientAction.ComposerEnter
                                ClientAction.ToggleOmniPalette
                                ClientAction.OpenModelSettings
                                ClientAction.InsertComposerBatch "batch"
                            ] do
                            let next, effects = apply action immersive
                            Expect.isTrue (hidden next) "stray composer and navigation actions keep the stage hidden"
                            Expect.isEmpty effects "viewing has no composer effects"
                            Expect.equal (ClientState.composerEditor next).Text "draft" "the draft is untouched"
                            Expect.equal next.focusOrigin.region FocusRegion.Avatar "stage keeps its focus"

                    testCase "a renderer failure preserves a hidden stage and the covered panel"
                    <| fun () ->
                        let apply action =
                            ClientTransition.update 0L (ClientEvent.Act action) >> fst

                        let covered =
                            ClientState.create (Path.GetTempPath()) "main"
                            |> QueryResponseFixtures.withPmx options
                            |> apply (ClientAction.OpenPanel PanelKind.Settings)
                            |> apply ClientAction.OpenModelSettings

                        let failed =
                            covered
                            |> apply (ClientAction.Avatar(AvatarAction.SetUiHidden true))
                            |> apply (ClientAction.AvatarNotice "Renderer failed")

                        Expect.isTrue failed.interaction.avatar.Value.uiHidden "renderer failure keeps the hidden root"
                        Expect.equal failed.notice (Some "Renderer failed") "the error reaches the viewing mode"
                        let restored = apply ClientAction.Escape failed
                        Expect.equal restored.focusOrigin covered.focusOrigin "restores the covered view's focus"

                        Expect.equal
                            restored.panel.Value.scope
                            covered.panel.Value.scope
                            "restores the same panel scope"

                        Expect.equal
                            restored.coveredPanels.Length
                            covered.coveredPanels.Length
                            "retains the covered panel stack"

                    testCase "avatar commands change snapshot diagnostics and camera state"
                    <| fun () ->
                        let apply action state =
                            ClientTransition.update 0L (ClientEvent.Act action) state

                        let avatar (state: ClientSnapshot) = state.interaction.avatar |> Option.get

                        let initial =
                            ClientState.create (Path.GetTempPath()) "main"
                            |> QueryResponseFixtures.withPmx options

                        let changed, _ = apply (ClientAction.Avatar(AvatarAction.Orbit(0.2f, 0.1f))) initial

                        let diagnostics, _ =
                            changed
                            |> apply ClientAction.OpenOmniPalette
                            |> fst
                            |> apply (ClientAction.SetOmniEditor(TextEditor "Diagnostics"))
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
                            |> apply ClientAction.OpenOmniPalette
                            |> fst
                            |> apply (ClientAction.SetOmniEditor(TextEditor "Reset camera"))
                            |> fst
                            |> apply (ClientAction.AcceptOmni None)

                        Expect.equal
                            (avatar reset).camera
                            (avatar initial).camera
                            "omni reset restores the default camera"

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
                                        {
                                            Center = Vector3.Zero
                                            Radius0 = Vector3.Zero
                                            Radius1 = Vector3.Zero
                                        }
                            }

                        let matrices =
                            [|
                                Matrix4x4.CreateRotationZ(MathF.PI / 3.f)
                                Matrix4x4.CreateRotationZ(-MathF.PI / 3.f)
                            |]

                        let skinning = Skinning.Evaluator(matrices)
                        let p = skinning.Position(vertex, vertex.Position)
                        Expect.isTrue (Vector3.Distance(p, Vector3.UnitX) < 0.00001f) "spherical twist retains radius"

                        let linear = skinning.Position({ vertex with Sdef = None }, vertex.Position)

                        Expect.isTrue
                            (abs (linear.Length() - 0.5f) < 0.00001f)
                            "linear fixture exhibits the volume loss"

                        for weight in [ 0.f; 1.f ] do
                            let v =
                                { vertex with
                                    Weights = [| weight; 1.f - weight |]
                                }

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
                                        {
                                            Center = Vector3(1.f, 2.f, 3.f)
                                            Radius0 = Vector3(2.f, 1.f, 4.f)
                                            Radius1 = Vector3(-1.f, 4.f, 2.f)
                                        }
                            }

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
                    testCase "options accept only absolute model paths and defined display values"
                    <| fun () ->
                        let root = Path.GetTempPath()

                        for model in [ "relative.pmx"; Path.Combine(root, "model.pmd"); "" ] do
                            Expect.isError
                                (AvatarOptions.tryValidate { options with Model = model })
                                "invalid model path"

                        for json in
                            [
                                """{"model":"x","model":"y"}"""
                                """{"unexpected":1}"""
                                TestJson.text (
                                    TestJson.objectValue [ "model", box (options.Model); "poses", box ("ignored") ]
                                )
                                TestJson.text (
                                    TestJson.objectValue [ "model", box (options.Model); "display", box ("window") ]
                                )
                                TestJson.text (
                                    TestJson.objectValue [ "model", box (options.Model); "display", box (true) ]
                                )
                                TestJson.text (
                                    TestJson.objectValue [ "model", box (options.Model); "layout", box ("cinema") ]
                                )
                                TestJson.text (
                                    TestJson.objectValue [ "model", box (options.Model); "lighting", box ("authored") ]
                                )
                                """{"model":"/tmp/model.pmx","color":"sepia"}"""
                                """{"model":"/tmp/model.pmx","color":null}"""
                                """{"model":"/tmp/model.pmx","color":false}"""
                                """{"model":"/tmp/model.pmx","color":"mono","color":"color"}"""
                                "[]"
                            ] do
                            use document = JsonDocument.Parse json
                            Expect.isError (AvatarOptions.tryParse document.RootElement) "strict avatar options"

                        let defaultOptions =
                            { options with
                                Display = AvatarDisplay.Auto
                            }

                        let minimal =
                            TestJson.element (TestJson.objectValue [ "model", box (options.Model) ])

                        Expect.equal (AvatarOptions.parse minimal) (Some defaultOptions) "omitted fields use defaults"

                        for display, key in
                            [
                                AvatarDisplay.Auto, "auto"
                                (AvatarDisplay.Cell CellDisplay.Chars), "chars"
                                (AvatarDisplay.Cell CellDisplay.Pixel), "pixel"
                                (AvatarDisplay.Cell CellDisplay.Braille), "braille"
                                AvatarDisplay.Kitty, "kitty"
                                AvatarDisplay.Sixel, "sixel"
                            ] do
                            let configured =
                                { defaultOptions with
                                    Display = display
                                }

                            let json = AvatarOptions.toJson (Some configured)

                            if display = AvatarDisplay.Auto then
                                Expect.isFalse (json.TryGetProperty("display") |> fst) "default auto is omitted"
                            else
                                Expect.equal (json.GetProperty("display").GetString()) key "lowercase wire value"

                            Expect.isFalse (json.TryGetProperty("color") |> fst) "default color is omitted"
                            Expect.equal (AvatarOptions.parse json) (Some configured) "display round-trips"

                            let mono =
                                { configured with
                                    Color = StageColor.Mono
                                }

                            let json = AvatarOptions.toJson (Some mono)
                            Expect.equal (json.GetProperty("color").GetString()) "mono" "mono persists"
                            Expect.equal (AvatarOptions.parse json) (Some mono) "mono round-trips"

                            let upper =
                                TestJson.element (
                                    TestJson.objectValue
                                        [ "model", box (options.Model); "display", box (key.ToUpperInvariant()) ]
                                )

                            Expect.equal (AvatarOptions.parse upper) (Some configured) "display accepts uppercase"

                        for key in [ "split"; "cinema"; "full" ] do
                            let legacy =
                                TestJson.element (
                                    TestJson.objectValue [ "model", box (options.Model); "layout", box (key) ]
                                )

                            Expect.isError (AvatarOptions.tryParse legacy) "legacy layout keys are rejected"

                    testCase "PMX uses the shared cell ring and appends only an available or explicit image mode"
                    <| fun () ->
                        let chars = AvatarRenderMode.Cell CellDisplay.Chars
                        let pixel = AvatarRenderMode.Cell CellDisplay.Pixel
                        let braille = AvatarRenderMode.Cell CellDisplay.Braille

                        let resolve display caps =
                            let opts = { options with Display = display }

                            AvatarInteraction.display
                                (AvatarInteraction.automaticGraphics (Some caps))
                                (Some opts)
                                CompanionOptions.defaults

                        let mode =
                            function
                            | StageDisplay.Pmx(mode, _) -> mode
                            | StageDisplay.Companion _ -> failtest "expected PMX"

                        let cycle =
                            function
                            | StageDisplay.Pmx(current, preferred) ->
                                let next = AvatarInteraction.nextPmxDisplay current preferred

                                AvatarInteraction.display
                                    preferred
                                    (Some { options with Display = next })
                                    CompanionOptions.defaults
                            | StageDisplay.Companion _ -> failtest "expected PMX"

                        for kitty, sixel, image in
                            [
                                true, false, Some AvatarRenderMode.Graphics
                                true, true, Some AvatarRenderMode.Graphics
                                false, true, Some AvatarRenderMode.Sixel
                                false, false, None
                            ] do
                            let caps =
                                { TerminalCapabilities.Unknown with
                                    KittyGraphics = kitty
                                    Sixel = sixel
                                }

                            Expect.equal
                                (resolve AvatarDisplay.Auto caps |> mode)
                                (defaultArg image chars)
                                "automatic mode"

                            let start = resolve (AvatarDisplay.Cell CellDisplay.Chars) caps
                            let expected = [ chars; pixel; braille ] @ Option.toList image @ [ chars ]

                            let actual =
                                List.scan (fun stage _ -> cycle stage) start expected.Tail |> List.map mode

                            Expect.equal actual expected "automatic image step follows the cell ring when available"

                        for remote, multiplexed in [ true, false; false, true; true, true ] do
                            let caps =
                                { TerminalCapabilities.Unknown with
                                    RemoteSession = remote
                                    Multiplexed = multiplexed
                                    KittyGraphics = true
                                    Sixel = true
                                }

                            let stage = resolve AvatarDisplay.Auto caps

                            let actual =
                                List.scan (fun stage _ -> cycle stage) stage [ (); (); () ] |> List.map mode

                            Expect.equal
                                actual
                                [ chars; pixel; braille; chars ]
                                "remote and multiplexed Auto stays in cells"

                            for display, image in
                                [
                                    AvatarDisplay.Kitty, AvatarRenderMode.Graphics
                                    AvatarDisplay.Sixel, AvatarRenderMode.Sixel
                                ] do
                                let initial = resolve display caps

                                let actual =
                                    List.scan (fun stage _ -> cycle stage) initial [ (); (); (); () ]
                                    |> List.map mode

                                Expect.equal
                                    actual
                                    [ image; chars; pixel; braille; image ]
                                    "explicit image stays preferred"

                    testCase
                        "graphics preference recomputes on capability changes rather than palette and cell size refresh"
                    <| fun () ->
                        let caps =
                            { TerminalCapabilities.Unknown with
                                KittyGraphics = true
                                Sixel = true
                            }

                        let forced =
                            { options with
                                Display = AvatarDisplay.Sixel
                            }

                        let chars =
                            { options with
                                Display = (AvatarDisplay.Cell CellDisplay.Chars)
                            }

                        let preferred caps =
                            AvatarInteraction.automaticGraphics (Some caps)

                        let stage =
                            AvatarInteraction.display (preferred caps) (Some forced) CompanionOptions.defaults

                        Expect.equal
                            stage
                            (StageDisplay.Pmx(AvatarRenderMode.Sixel, Some AvatarDisplay.Sixel))
                            "explicit Sixel overrides automatic Kitty"

                        let paletteChanged =
                            { caps with
                                Foreground = Some(0uy, 0uy, 0uy)
                                Background = Some(255uy, 255uy, 226uy)
                                CellPixels = Some(10, 20)
                            }

                        Expect.equal
                            (preferred caps)
                            (preferred paletteChanged)
                            "palette and metrics leave graphics alone"

                        let probed = { paletteChanged with Sixel = false }

                        let refreshed =
                            AvatarInteraction.display (preferred probed) (Some chars) CompanionOptions.defaults

                        Expect.equal
                            refreshed
                            (StageDisplay.Pmx(AvatarRenderMode.Cell CellDisplay.Chars, Some AvatarDisplay.Kitty))
                            "capability observation determines the next image mode"

                        let automatic =
                            { options with
                                Display = AvatarDisplay.Auto
                            }

                        Expect.equal
                            (AvatarInteraction.display (preferred caps) (Some automatic) CompanionOptions.defaults)
                            (StageDisplay.Pmx(AvatarRenderMode.Graphics, Some AvatarDisplay.Kitty))
                            "Config derives effective and preferred modes"

                    testCase "texture buffer validation rejects malformed programmatic images"
                    <| fun () ->
                        let texture: TextureImage =
                            {
                                Width = 2
                                Height = 1
                                Rgba = Array.zeroCreate 8
                            }

                        TextureImage.validateBuffer texture

                        let malformedImages =
                            [
                                { texture with
                                    Rgba = Array.zeroCreate 7
                                }
                                { texture with
                                    Rgba = Array.zeroCreate 9
                                }
                                { texture with Width = 0; Rgba = [||] }
                                { texture with Height = -1 }
                                { texture with
                                    Rgba = Unchecked.defaultof<_>
                                }
                                { texture with
                                    Width = Int32.MaxValue
                                    Height = Int32.MaxValue
                                }
                            ]

                        for malformed in malformedImages do
                            Expect.throwsT<ArgumentException>
                                (fun () -> TextureImage.validateBuffer malformed)
                                "invalid dimensions or RGBA length are rejected before upload"

                    testCaseTask "GPU renderer rejects a truncated albedo before loading the material profile"
                    <| fun () ->
                        Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
                            task {
                                let path = Path.Combine(root, "fixture.pmx")
                                writePmx path [ 3 ] [] None
                                let loaded = Model.load path

                                let malformed =
                                    { loaded with
                                        Textures =
                                            [|
                                                {
                                                    Width = 2
                                                    Height = 1
                                                    Rgba = Array.zeroCreate 4
                                                }
                                            |]
                                    }

                                // A missing profile also prevents GPU initialization if validation regresses.
                                let missingProfile = Path.Combine(root, "missing.json")

                                Expect.throwsC
                                    (fun () ->
                                        use _renderer =
                                            new GpuRaster.Renderer(malformed, materialProfile = missingProfile)

                                        ())
                                    (fun error ->
                                        match error with
                                        | :? ArgumentException as invalid ->
                                            Expect.equal
                                                invalid.ParamName
                                                "texture"
                                                "the texture fails validation first"
                                        | _ -> failtestf "Expected ArgumentException, got %O" error)
                            })

                    testCase "texture budget admits the exact total and rejects additional maps"
                    <| fun () ->
                        let budget = TextureBudget()
                        budget.Reserve 134217728L
                        budget.Reserve 134217728L
                        Expect.throwsT<InvalidOperationException> (fun () -> budget.Reserve 1L) "combined pixel budget"
                        Expect.throwsT<InvalidOperationException> (fun () -> budget.Reserve -1L) "negative allocation"
                        budget.Reserve 0L
                    testCaseTask
                        "PMX albedo aliases preserve alpha while Toon and sphere share one budgeted opaque copy"
                    <| fun () ->
                        Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
                            task {
                                writeTransparentTga (Path.Combine(root, "transparent.tga"))
                                let path = Path.Combine(root, "aliases.pmx")

                                writePmxFixtureWithIk
                                    []
                                    None
                                    None
                                    true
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
                                    Expect.equal material.SphereTexture toon "sphere aliases share the opaque index"

                                let albedoImage, opaqueImage = model.Textures[albedo], model.Textures[toon]
                                Expect.equal albedoImage[0, 0] (Rgba32(10uy, 20uy, 30uy, 128uy)) "albedo RGBA"
                                Expect.equal opaqueImage[0, 0] (Rgba32(10uy, 20uy, 30uy, 255uy)) "opaque RGBA"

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
                                GpuCompletion.wait
                                    (fun () -> false)
                                    CancellationToken.None
                                    (TimeSpan.FromMilliseconds 10.))
                            "pending readback is bounded"
                    testCase "portrait anchor uses rest head or translated mesh bounds"
                    <| fun () ->
                        let position = Vector3(0.f, 8.f, 1.f)

                        let headed =
                            { model with
                                Bones = [| bone "頭" position -1 |]
                            }

                        Expect.equal (Camera.faceAnchor headed) position "rest head needs no named material"

                        let fallback = Camera.faceAnchor model

                        Expect.isLessThan
                            (Vector3.Distance(fallback, Vector3(0.f, 9.85f, 1.f)))
                            0.0001f
                            "upper mesh target"

                        let offset = Vector3(7.f, -3.f, 5.f)

                        for source in [ model; headed ] do
                            let shifted =
                                { source with
                                    Vertices =
                                        source.Vertices
                                        |> Array.map (fun v ->
                                            { v with
                                                Position = v.Position + offset
                                            })
                                    Bones =
                                        source.Bones
                                        |> Array.map (fun b ->
                                            { b with
                                                Position = b.Position + offset
                                            })
                                }

                            Expect.isLessThan
                                (Vector3.Distance(Camera.faceAnchor shifted, Camera.faceAnchor source + offset))
                                0.0001f
                                "framing follows translated geometry"
                    testCase "secondary motion preserves constraints, deterministic steps and reset boundaries"
                    <| fun () ->
                        let source =
                            { model with
                                Bones = [| bone "root" Vector3.Zero -1; bone "spring" Vector3.Zero 0 |]
                            }

                        let spring: SecondaryMotion.Spring =
                            {
                                Bone = 1
                                Tip = Vector3.UnitX
                                Stiffness = 4.f
                                Damping = 3.f
                                Gravity = Vector3(0.f, -2.f, 0.f)
                                Radius = 0.04f
                                MaxAngle = 0.6f
                            }

                        let profile: SecondaryMotion.Profile =
                            {
                                Springs = [| spring |]
                                Colliders = [||]
                                ExplicitJson = false
                            }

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
                                Bones = [| bone "root" Vector3.Zero -1; bone "spring" Vector3.Zero 0 |]
                            }

                        let center = Vector3(0.95f, -0.35f, 0.f)

                        let profile: SecondaryMotion.Profile =
                            {
                                Springs =
                                    [|
                                        {
                                            Bone = 1
                                            Tip = Vector3.UnitX
                                            Stiffness = 4.f
                                            Damping = 5.f
                                            Gravity = Vector3(0.f, -2.f, 0.f)
                                            Radius = 0.04f
                                            MaxAngle = 0.8f
                                        }
                                    |]
                                Colliders =
                                    [|
                                        {
                                            Bone = 0
                                            Start = center
                                            End = center
                                            Radius = 0.15f
                                        }
                                    |]
                                ExplicitJson = false
                            }

                        let e = Animator.Evaluator(source, motion = profile)

                        for i in 0..600 do
                            let pose =
                                e.Evaluate
                                    { Scene.initial with
                                        Time = float i / 120.
                                    }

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
                                Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
                                    task {
                                        let digest = String.replicate 64 "A"

                                        let source =
                                            { model with
                                                SourceSha256 = Some digest
                                                Bones = [| bone "root" Vector3.Zero -1; bone "spring" Vector3.Zero 0 |]
                                            }

                                        let path = Path.Combine(root, "motion.json")

                                        let json =
                                            TestJson.text (
                                                TestJson.objectValue
                                                    [
                                                        "modelSha256", box (digest)
                                                        "springs",
                                                        box (
                                                            [|
                                                                (TestJson.objectValue
                                                                    [
                                                                        "bone", box (1)
                                                                        "name", box ("spring")
                                                                        "tip", box ([| 1.f; 0.f; 0.f |])
                                                                        "stiffness", box (10.f)
                                                                        "damping", box (5.f)
                                                                        "gravity", box ([| 0.f; -1.f; 0.f |])
                                                                        "radius", box (0.1f)
                                                                        "maxAngle", box (0.5f)
                                                                    ])
                                                            |]
                                                        )
                                                        "colliders", box (([||]: obj array))
                                                    ]
                                            )

                                        File.WriteAllText(path, json)
                                        let profile = SecondaryMotion.load source path
                                        Expect.equal profile.Springs[0].Bone 1 "explicit index is retained"
                                        let evaluator = StageRenderer.createAnimator source (Some path)
                                        evaluator.Evaluate Scene.initial |> ignore

                                        for bad in
                                            [
                                                json.Replace(digest, String.replicate 64 "B")
                                                json.Replace("\"spring\"", "\"wrong\"")
                                                "{\"version\":1," + json.Substring(1)
                                                json.Replace("\"colliders\":[]", "\"colliders\":[],\"colliders\":[]")
                                                json.Replace("\"stiffness\":10", "\"stiffness\":-1")
                                                json.Replace("\"radius\":0.1", "\"radius\":0.1,\"unknown\":0")
                                            ] do
                                            File.WriteAllText(path, bad)

                                            Expect.throws
                                                (fun () -> SecondaryMotion.load source path |> ignore)
                                                "invalid profile fails"

                                        Expect.throws
                                            (fun () ->
                                                SecondaryMotion.validate
                                                    source
                                                    { profile with
                                                        Springs = Array.create 2 profile.Springs[0]
                                                    }
                                                |> ignore)
                                            "duplicate spring rejected"

                                        let withCollider =
                                            { profile with
                                                Colliders =
                                                    [|
                                                        {
                                                            Bone = 1
                                                            Start = Vector3.Zero
                                                            End = Vector3.UnitX
                                                            Radius = 0.1f
                                                        }
                                                    |]
                                            }

                                        Expect.isTrue
                                            withCollider.ExplicitJson
                                            "record copies preserve the profile source"

                                        return
                                            Expect.throws
                                                (fun () -> SecondaryMotion.validate source withCollider |> ignore)
                                                "dynamic collider feedback rejected"
                                    })

                        }
                    testCase "speech owns vowel shapes and blinks suppress competing eyelid expressions"
                    <| fun () ->
                        let source =
                            { model with
                                Bones = [| bone "root" Vector3.Zero -1 |]
                                Morphs =
                                    [|
                                        for name in [ "まばたき"; "びっくり"; "なごみ"; "お"; "ω"; "あ" ] -> Morph.vertex name [||]
                                    |]
                            }

                        let e = Animator.Evaluator source

                        for expression, mouth, eye in [ Expression.Surprise, 3, 1; Expression.Shy, 4, 2 ] do
                            let state =
                                { Scene.initial with
                                    Time = 4.56
                                    SpeakingUntil = 10.
                                    Expression = expression
                                }

                            let talking = (e.Evaluate state).MorphWeights |> Array.copy
                            Expect.equal talking[mouth] 0.f "speech replaces emotional vowel"
                            Expect.isGreaterThan talking[5] 0.f "speech vowel remains active"
                            Expect.isGreaterThan talking[0] 0.99f "blink closes eyelid"
                            Expect.isLessThan talking[eye] 0.0001f "eyelid expressions yield to blink"

                            let silent =
                                (e.Evaluate
                                    { state with
                                        Time = 1.
                                        SpeakingUntil = 0.
                                    })
                                    .MorphWeights

                            Expect.isGreaterThan silent[mouth] 0.f "expression vowel returns outside speech"
                            Expect.isGreaterThan silent[eye] 0.f "expression returns outside blink"
                    testCase "streaming and question smiles keep natural blinking"
                    <| fun () ->
                        let evaluator = Animator.Evaluator expressionModel

                        for action, speakingUntil in [ Action.Idle, 20.; Action.Nod, 0. ] do
                            let state =
                                { Scene.initial with
                                    Expression = Expression.Happy
                                    Action = action
                                    ActionStart = 3.25
                                    SpeakingUntil = speakingUntil
                                }

                            for time in [ 4.; 4.56; 5.; 13.96 ] do
                                let weights = (evaluator.Evaluate { state with Time = time }).MorphWeights
                                Expect.equal weights[1] 0.f "the closed-eye smile stays off"
                                Expect.isGreaterThan weights[2] 0.f "the open-eyed smile stays active"

                                if time = 4.56 || time = 13.96 then
                                    Expect.isGreaterThan weights[0] 0.99f "the scheduled blink still closes the eyes"
                                else
                                    Expect.isLessThan weights[0] 0.05f "the eyes open between blinks"

                                if time < speakingUntil then
                                    Expect.equal weights[3] 0.f "speech owns the mouth"
                                    Expect.isGreaterThan weights[4] 0.f "the speech vowel stays active"
                                else
                                    Expect.isGreaterThan
                                        weights[3]
                                        0.f
                                        "the quiet expression also smiles with the mouth"

                    testCase "unbound bones keep rest rotations while standard mouth binding animates"
                    <| fun () ->
                        let source =
                            { model with
                                Bones =
                                    [|
                                        bone "root" Vector3.Zero -1
                                        bone "ツインテ" Vector3.UnitY 0
                                        bone "右人指１" Vector3.One 0
                                    |]
                                Morphs = [| Morph.vertex "あ" [||]; Morph.vertex "custom" [||] |]
                            }

                        let animator = Animator.Evaluator source

                        for time in [ 0.; 1.; 2. ] do
                            let pose =
                                animator.Evaluate
                                    { Scene.initial with
                                        Time = time
                                        SpeakingUntil = 10.
                                    }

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
                                {
                                    State = Scene.initial
                                    Columns = 80
                                    Rows = 20
                                    CellPixelWidth = 8
                                    CellPixelHeight = 16
                                    Scrims = []
                                    Animating = false
                                    MotionActive = false
                                    InputChangedAt = 0L
                                }

                            use coordinator =
                                new FrameCoordinator(capture, (fun _ _ -> raise problem), ignore, failed.SetResult, 60.)

                            coordinator.Start()
                            do! failed.Task.WaitAsync(TimeSpan.FromSeconds 2.)

                            Expect.equal
                                coordinator.Failure
                                (Some(problem :> exn))
                                "the original error reaches the client"

                            do! coordinator.CloseAsync()
                        }
                    testCaseTask "concurrent frame coordinator stops await the pending frame together"
                    <| fun () ->
                        task {
                            let entered =
                                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            let release =
                                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            let inputs =
                                RenderInputs(Scene.initial, AnimationTime.Start(Stopwatch.GetTimestamp()), 80, 20)

                            let render (request: FrameRequest) _ =
                                task {
                                    entered.SetResult()
                                    do! release.Task
                                    return RenderedViewport.Frame(new CellFrame(request.Columns, request.Rows))
                                }

                            use coordinator = new FrameCoordinator(inputs.Capture, render, ignore, ignore, 60.)
                            coordinator.Start()
                            let deadline = TimeSpan.FromSeconds 3.
                            do! entered.Task.WaitAsync deadline

                            let closing = coordinator.StopAsync CancellationToken.None
                            let joining = coordinator.CloseAsync()

                            try
                                Expect.isTrue (obj.ReferenceEquals(closing, joining)) "both callers join one cleanup"
                                Expect.isFalse joining.IsCompleted "the active frame still belongs to the coordinator"
                            finally
                                release.SetResult()

                            do! Task.WhenAll(closing, joining).WaitAsync deadline
                            Expect.isNone (coordinator.Take()) "the retired frame was released"
                        }

                    testCaseTask "an expired shutdown grace cancels the frame without reporting a renderer fault"
                    <| fun () ->
                        task {
                            let entered =
                                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            let inputs =
                                RenderInputs(Scene.initial, AnimationTime.Start(Stopwatch.GetTimestamp()), 80, 20)

                            let render _ (token: CancellationToken) =
                                task {
                                    entered.SetResult()
                                    do! Task.Delay(Timeout.InfiniteTimeSpan, token)
                                    return failtest "The frame must be cancelled."
                                }

                            use coordinator = new FrameCoordinator(inputs.Capture, render, ignore, ignore, 60.)
                            coordinator.Start()
                            let deadline = TimeSpan.FromSeconds 3.
                            do! entered.Task.WaitAsync deadline
                            do! coordinator.StopAsync(CancellationToken(true)).WaitAsync deadline
                            Expect.isNone coordinator.Failure "expired grace is an ordinary shutdown"
                        }

                    testList
                        "interruptible frame pacing"
                        [
                            for publishDuringRender in [ false; true ] ->
                                testCaseTask (
                                    if publishDuringRender then
                                        "input during render"
                                    else
                                        "input during wait"
                                )
                                <| fun () ->
                                    task {
                                        let clock = AnimationTime.Start(Stopwatch.GetTimestamp())
                                        let inputs = RenderInputs(Scene.initial, clock, 80, 20)

                                        let first =
                                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                                        let waiting =
                                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                                        let release =
                                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                                        let second =
                                            TaskCompletionSource<FrameRequest>(
                                                TaskCreationOptions.RunContinuationsAsynchronously
                                            )

                                        let third =
                                            TaskCompletionSource<FrameRequest>(
                                                TaskCreationOptions.RunContinuationsAsynchronously
                                            )

                                        let mutable captures = 0
                                        let mutable renders = 0

                                        let capture () =
                                            let request = inputs.Capture()

                                            if Interlocked.Increment(&captures) = 2 then
                                                waiting.SetResult()

                                            request

                                        let render request (token: CancellationToken) =
                                            task {
                                                match Interlocked.Increment(&renders) with
                                                | 1 ->
                                                    first.SetResult()

                                                    if publishDuringRender then
                                                        do! release.Task.WaitAsync(token)
                                                | 2 -> second.SetResult request
                                                | 3 -> third.SetResult request
                                                | _ -> ()

                                                return
                                                    RenderedViewport.Frame(new CellFrame(request.Columns, request.Rows))
                                            }

                                        use coordinator = new FrameCoordinator(capture, render, ignore, ignore, 1.)
                                        coordinator.Start()
                                        let deadline = TimeSpan.FromSeconds 3.
                                        do! first.Task.WaitAsync deadline

                                        if not publishDuringRender then
                                            do! waiting.Task.WaitAsync deadline

                                        let drag yaw =
                                            inputs.Publish({ Scene.initial with Yaw = yaw }, clock, 80, 20) |> ignore
                                            coordinator.Wake()

                                        drag 0.1f
                                        release.SetResult()
                                        let! moving = second.Task.WaitAsync(TimeSpan.FromMilliseconds 650.)
                                        Expect.equal moving.State.Yaw 0.1f "the first input bypasses the calm interval"

                                        for i in 2..20 do
                                            drag (float32 i * 0.1f)

                                        do! Task.Delay 120

                                        Expect.isFalse
                                            third.Task.IsCompleted
                                            "ongoing input still waits for the active slot"

                                        let! latest = third.Task.WaitAsync deadline
                                        Expect.equal latest.State.Yaw 2.f "the next slot uses the latest drag input"
                                    }
                        ]

                    testCase "frame acceptance rejects obsolete discrete intent and frozen time"
                    <| fun () ->
                        let request =
                            {
                                State = Scene.initial
                                Columns = 80
                                Rows = 20
                                CellPixelWidth = 8
                                CellPixelHeight = 16
                                Scrims = []
                                Animating = false
                                MotionActive = false
                                InputChangedAt = 0L
                            }

                        Expect.isFalse (FrameAcceptance.accepts request { request with Columns = 81 }) "resize"

                        Expect.isFalse
                            (FrameAcceptance.accepts request { request with CellPixelWidth = 10 })
                            "cell pixels"

                        Expect.isFalse
                            (FrameAcceptance.accepts
                                request
                                { request with
                                    State = { Scene.initial with Time = 1. }
                                })
                            "frozen time"

                        Expect.isFalse
                            (FrameAcceptance.accepts
                                request
                                { request with
                                    State =
                                        { Scene.initial with
                                            Expression = Expression.Happy
                                        }
                                })
                            "expression"

                        Expect.isTrue
                            (FrameAcceptance.accepts
                                request
                                { request with
                                    State = { Scene.initial with Yaw = 0.2f }
                                    MotionActive = true
                                })
                            "continuous camera and pacing may lead"
                    testCase "avatar manifest contains the shader, atlas and license bytes"
                    <| fun () ->
                        let repo = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../.."))
                        let source = Path.Combine(repo, "src/Galatea.App/Avatar")

                        let studio =
                            Path.Combine(
                                repo,
                                "artifacts/avatar-native/gpu",
                                System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier,
                                "studio.bin"
                            )

                        let expected =
                            [
                                for name in
                                    [
                                        "adaptive.wgsl"
                                        "bloom.wgsl"
                                        "resolve.wgsl"
                                        "scene.wgsl"
                                        "skinning.wgsl"
                                        "stage-visuals.wgsl"
                                        "glyphs.bin"
                                    ] do
                                    yield "avatar/shaders/" + name, Path.Combine(source, "Assets/shaders", name)
                                for name in [ "Fairfax-HD-OFL.txt"; "NOTICE.txt"; "wgpu-APACHE.txt"; "wgpu-MIT.txt" ] do
                                    yield "avatar/licenses/" + name, Path.Combine(source, "Assets/licenses", name)
                                yield
                                    "avatar/licenses/DirectX-Headers-LICENSE",
                                    Path.Combine(source, "Native/vendor/directx-headers/LICENSE")
                                if File.Exists studio then
                                    yield "avatar/shaders/studio.bin", studio
                            ]

                        let names =
                            typeof<GlyphAtlas.Glyph>.Assembly.GetManifestResourceNames()
                            |> Array.filter (fun name -> name.StartsWith("avatar/", StringComparison.Ordinal))

                        Expect.equal
                            (Set.ofArray names)
                            (expected |> List.map fst |> Set.ofList)
                            "exact embedded avatar manifest"

                        for name, path in expected do
                            Expect.sequenceEqual (AvatarAssets.read name) (File.ReadAllBytes path) name

                    testCase "frame descriptor has the native 80-byte inline layout"
                    <| fun () ->
                        Expect.equal (sizeof<GpuRaster.AvatarFrameDescriptor>) 80 "managed stride"

                        Expect.isFalse
                            (RuntimeHelpers.IsReferenceOrContainsReferences<GpuRaster.AvatarFrameDescriptor>())
                            "no managed references"

                        let mutable desc =
                            GpuRaster.AvatarFrameDescriptor(
                                Target = Vector3(1.f, 2.f, 3.f),
                                Distance = 4.f,
                                Yaw = 5.f,
                                Pitch = 6.f,
                                PixelAspect = 7.f,
                                FloorAnchor = Vector2(8.f, 9.f),
                                Zoom = 10.f,
                                FarPlane = 11.f,
                                ModelHeight = 12.f,
                                ShadowScale = 13.f,
                                HeadPosition = Vector3(14.f, 15.f, 16.f),
                                HeadRadius = 17.f,
                                HeadForward = Vector3(18.f, 19.f, 20.f)
                            )

                        let bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(&desc, 1))

                        for i in 0..19 do
                            Expect.equal (BitConverter.ToSingle(bytes.Slice(i * 4, 4))) (float32 (i + 1)) $"float {i}"

                    testCase "material descriptor has the native 264-byte inline layout"
                    <| fun () ->
                        Expect.isFalse
                            (RuntimeHelpers.IsReferenceOrContainsReferences<GpuRaster.AvatarMaterialDesc>())
                            "no managed pointers"

                        Expect.equal (sizeof<GpuRaster.AvatarMaterialDesc>) 264 "managed stride"

                        Expect.equal
                            (System.Runtime.InteropServices.Marshal.SizeOf<GpuRaster.AvatarMaterialDesc>())
                            264
                            "native stride"

                    testCase "native error decoding accepts a full buffer without a terminator"
                    <| fun () ->
                        let full = Array.create 4096 (byte 'x')
                        Expect.equal (GpuRaster.decodeError full) (String('x', full.Length)) "full native diagnostic"
                        full[1] <- 0uy
                        Expect.equal (GpuRaster.decodeError full) "x" "terminated diagnostic"

                    testCase "native bridge rejects malformed asset tables before adapter selection"
                    <| fun () ->
                        let extension = if OperatingSystem.IsMacOS() then ".dylib" else ".so"

                        if
                            not (
                                File.Exists(Path.Combine(AppContext.BaseDirectory, "libgalatea-avatar-gpu" + extension))
                            )
                        then
                            skiptest "Build avatar-native to exercise the native validation boundary."

                        let bytes = [| 1uy; 2uy; 3uy |]

                        let reject entries message =
                            try
                                use _renderer = GpuRaster.createWithAssets entries 0 1 "cpu"
                                failtest "Invalid assets created a renderer."
                            with :? InvalidOperationException as error ->
                                Expect.equal error.Message ("GPU renderer: " + message) "native refusal"

                            Expect.sequenceEqual bytes [| 1uy; 2uy; 3uy |] "caller data remained intact"

                        let names = AvatarAssets.gpuNames ()

                        for missing in names do
                            let entries =
                                [|
                                    for name in names do
                                        if name <> missing then
                                            name, bytes
                                |]

                            reject entries ("Missing GPU asset: " + missing)

                        reject [| "scene.wgsl", bytes; "scene.wgsl", bytes |] "Duplicate GPU asset: scene.wgsl"

                        reject [||] "Missing GPU asset: scene.wgsl"
                        reject (Array.create 9 ("", bytes)) "Invalid GPU asset table."
                        reject [| "other.wgsl", bytes |] "Unknown GPU asset name."
                        reject [| "stage-visuals.wgsl" + String('x', 4078), bytes |] "Unknown GPU asset name."

                        for entry in [ "", bytes; "scene.wgsl", [||]; "studio.bin", Array.zeroCreate 1048577 ] do
                            reject [| entry |] "Invalid GPU asset name, data, or size."

                    testCase "GPU renderer imports keep the SafeHandle alive for every native operation"
                    <| fun () ->
                        use file =
                            File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Galatea.Client.dll"))

                        use image = new PEReader(file)
                        let metadata = image.GetMetadataReader()

                        let imports =
                            metadata.MethodDefinitions
                            |> Seq.map metadata.GetMethodDefinition
                            |> Seq.filter (fun m ->
                                let name = metadata.GetString m.Name

                                name.StartsWith("avatar_gpu_", StringComparison.Ordinal)
                                && name <> "avatar_gpu_create_from_assets"
                                && name <> "avatar_gpu_destroy")
                            |> Seq.toList

                        Expect.isNonEmpty imports "native GPU methods were found"

                        for m in imports do
                            let name = metadata.GetString m.Name
                            let mutable signature = metadata.GetBlobReader m.Signature
                            signature.ReadSignatureHeader() |> ignore
                            Expect.isGreaterThan (signature.ReadCompressedInteger()) 0 name
                            signature.ReadSignatureTypeCode() |> ignore
                            Expect.equal (signature.ReadSignatureTypeCode()) SignatureTypeCode.TypeHandle name

                            let handle =
                                metadata.GetTypeDefinition(
                                    TypeDefinitionHandle.op_Explicit (signature.ReadTypeHandle())
                                )

                            let parent =
                                metadata.GetTypeReference(TypeReferenceHandle.op_Explicit handle.BaseType)

                            Expect.equal
                                (metadata.GetString parent.Namespace, metadata.GetString parent.Name)
                                ("System.Runtime.InteropServices", "SafeHandle")
                                name

                    testCase "render input timestamps use the injected clock for initialization and publication"
                    <| fun () ->
                        let mutable now = 100L

                        let clock =
                            {
                                Anchor = now
                                Seconds = 0.
                                Paused = true
                            }

                        let inputs =
                            RenderInputs(Scene.initial, clock, 80, 20, getTimestamp = (fun () -> now))

                        Expect.equal (inputs.Capture()).InputChangedAt 100L "initial timestamp"
                        now <- 200L
                        inputs.Publish({ Scene.initial with Yaw = 0.1f }, clock, 80, 20) |> ignore
                        Expect.equal (inputs.Capture()).InputChangedAt 200L "publication timestamp"
                        inputs.Publish({ Scene.initial with Yaw = 0.2f }, clock, 80, 20) |> ignore
                        Expect.equal (inputs.Capture()).InputChangedAt 201L "same-tick publications remain ordered"

                    testCase "render inputs derive sleep at the published deadline on the animation clock"
                    <| fun () ->
                        let clock =
                            {
                                Anchor = 0L
                                Seconds = 29.
                                Paused = true
                            }

                        let inputs = RenderInputs(Scene.initial, clock, 80, 20)

                        let publish time deadline =
                            inputs.Publish(Scene.initial, { clock with Seconds = time }, 80, 20, ?sleepAt = deadline)

                        Expect.isTrue (publish 29. (Some 30.)) "a deadline-only update is published"
                        let before = inputs.Capture()
                        Expect.equal before.State.Presence AvatarPresence.Awake "before the deadline"
                        publish 30. (Some 30.) |> ignore
                        let atDeadline = inputs.Capture()
                        Expect.equal atDeadline.State.Presence AvatarPresence.Sleeping "at the deadline"
                        Expect.equal atDeadline.State.PresenceStart 30. "the deadline is the animation anchor"
                        Expect.equal atDeadline.State.PresenceFrom 0.f "sleep starts from awake"
                        publish 31.2 (Some 30.) |> ignore
                        let during = inputs.Capture()

                        Expect.floatClose
                            Accuracy.medium
                            (float (AvatarPresence.sleepWeight during.State))
                            0.5
                            "midpoint"

                        publish 32.4 (Some 30.) |> ignore
                        Expect.equal (AvatarPresence.sleepWeight (inputs.Capture()).State) 1.f "fully settled"
                        publish 32.4 None |> ignore

                        Expect.equal
                            (inputs.Capture()).State.Presence
                            AvatarPresence.Awake
                            "omission clears the deadline"

                        let waking =
                            { Scene.initial with
                                PresenceStart = 30.
                                PresenceFrom = 0.8f
                                Action = Action.Nod
                                ActionStart = 30.
                            }

                        let reversing =
                            inputs.Publish(waking, { clock with Seconds = 30.2 }, 80, 20, sleepAt = 30.2)

                        Expect.isTrue reversing "publish a wake interrupted by the idle deadline"
                        let reverted = inputs.Capture().State
                        Expect.equal reverted.Presence AvatarPresence.Sleeping "sleep begins during wake"
                        Expect.equal reverted.Action Action.Idle "a gesture cannot defer sleep"

                        Expect.equal
                            reverted.PresenceFrom
                            (AvatarPresence.sleepWeight { waking with Time = 30.2 })
                            "sleep starts from the wake blend at the deadline"

                        for changed in
                            [
                                { before.State with
                                    Presence = AvatarPresence.Sleeping
                                }
                                { before.State with
                                    PresenceStart = 10.
                                }
                                { before.State with
                                    PresenceFrom = 0.5f
                                }
                            ] do
                            Expect.isFalse
                                (FrameAcceptance.accepts before { before with State = changed })
                                "every transition field participates in frame acceptance"

                    testCase "click gaze fades to the current choreography baseline at nod expiry"
                    <| fun () ->
                        let clock =
                            {
                                Anchor = 0L
                                Seconds = 0.
                                Paused = true
                            }

                        let nod =
                            { Scene.initial with
                                Action = Action.Nod
                                ActionStart = 10.
                                Gaze = Vector2(0.18f, -0.06f)
                            }

                        let inputs = RenderInputs(nod, clock, 80, 20)
                        let target = Vector2(-0.5f, 0.7f)

                        let capture state time =
                            inputs.Publish(state, { clock with Seconds = time }, 80, 20, clickGaze = target)
                            |> ignore

                            inputs.Capture().State

                        Expect.equal (capture nod 10.).Gaze nod.Gaze "the glance starts at the baseline"
                        let peak = capture nod 11.5
                        Expect.equal peak.Gaze (Vector2.Lerp(nod.Gaze, target, 0.35f)) "the glance eases toward the hit"

                        let streaming =
                            { nod with
                                Gaze = Vector2(0.f, 0.08f)
                                Expression = Expression.Happy
                            }

                        let fading = capture streaming 12.25

                        Expect.equal
                            fading.Gaze
                            (Vector2.Lerp(streaming.Gaze, target, 0.175f))
                            "the glance fades toward the new baseline"

                        let settled = capture streaming 12.5
                        Expect.equal settled.Action Action.Idle "the nod expires at two and a half seconds"
                        Expect.equal settled.Gaze streaming.Gaze "the latest baseline is restored exactly"
                        Expect.equal settled.Expression streaming.Expression "click expiry keeps the new expression"

                    testCase "procedural sleep and wake preserve pose continuity and keep sleeping feet planted"
                    <| fun () ->
                        let at y = Vector3(0.f, y, 0.f)

                        let source =
                            { model with
                                Bones =
                                    [|
                                        bone "センター" (at 4.f) -1
                                        bone "下半身" (at 5.f) 0
                                        bone "左足" (Vector3(0.7f, 4.f, 0.f)) 1
                                        bone "左足首" (Vector3(0.7f, 0.f, 0.f)) 2
                                        bone "上半身" (at 5.f) 0
                                        bone "上半身2" (at 7.f) 4
                                        bone "首" (at 8.f) 5
                                        bone "頭" (at 9.f) 6
                                        bone "左肩" (Vector3(1.f, 8.f, 0.f)) 5
                                        bone "左腕" (Vector3(2.f, 7.f, 0.f)) 8
                                        bone "左ひじ" (Vector3(3.f, 6.f, 0.f)) 9
                                        bone "左手首" (Vector3(4.f, 5.f, 0.f)) 10
                                        bone "両目" (at 9.5f) 7
                                        bone "hair" (Vector3(0.f, 9.f, 0.5f)) 7
                                    |]
                                Morphs = [| for name in [ "まばたき"; "なごみ"; "にこり"; "笑い" ] -> Morph.vertex name [||] |]
                                RigidBodies =
                                    [|
                                        {
                                            Name = "hair"
                                            Bone = 13
                                            Group = 1uy
                                            CollisionMask = 0xffffus
                                            Shape = 0uy
                                            Size = Vector3(0.15f, 0.f, 0.f)
                                            Position = Vector3(0.f, 8.5f, 0.7f)
                                            Rotation = Vector3.Zero
                                            Mass = 1.f
                                            LinearDamping = 0.5f
                                            AngularDamping = 0.5f
                                            Mode = 1uy
                                        }
                                    |]
                            }

                        let evaluator = Animator.Evaluator source

                        let sleeping =
                            { Scene.initial with
                                Presence = AvatarPresence.Sleeping
                                PresenceStart = -10.
                                PresenceFrom = 1.f
                            }

                        let settled = evaluator.Evaluate sleeping
                        let sleepingHead = Vector3.TransformNormal(Vector3.UnitY, settled.Matrices[7])
                        let chest = settled.Matrices[5]
                        Expect.isGreaterThan sleepingHead.Z 0.20f "sleeping head bows"
                        Expect.isGreaterThan (abs sleepingHead.X) 0.06f "sleeping head tilts"
                        Expect.equal settled.MorphWeights[0] 1.f "sleep closes the eyes"
                        Expect.equal settled.MorphWeights[1] 0.25f "sleep adds a serene expression"

                        Expect.allEqual
                            settled.Matrices[..3]
                            Matrix4x4.Identity
                            "center, lower body and leg are planted"

                        let nextBreath =
                            evaluator.Evaluate
                                { sleeping with
                                    Time = 1.3
                                    Gaze = Vector2.One
                                }

                        Expect.notEqual nextBreath.Matrices[5] chest "sleep breathing moves the chest"
                        Expect.allEqual nextBreath.Matrices[..3] Matrix4x4.Identity "breathing keeps the leg planted"

                        Expect.equal
                            (Vector3.TransformNormal(Vector3.UnitZ, nextBreath.Matrices[12]))
                            (Vector3.TransformNormal(Vector3.UnitZ, nextBreath.Matrices[7]))
                            "sleep suppresses procedural eye motion"

                        Expect.equal nextBreath.MorphWeights[0] 1.f "eyes stay closed throughout sleep"

                        let wake state time =
                            let current = { state with Time = time }

                            { current with
                                Presence = AvatarPresence.Awake
                                PresenceStart = time
                                PresenceFrom = AvatarPresence.sleepWeight current
                            }

                        let fall =
                            { sleeping with
                                PresenceStart = 2.5
                                PresenceFrom = 0.f
                            }

                        let resume = wake fall 3.4
                        let before = evaluator.Evaluate { fall with Time = resume.Time }
                        let priorBones = Array.copy before.Matrices
                        let priorMorphs = Array.copy before.MorphWeights
                        let after = evaluator.Evaluate resume
                        Expect.isTrue (resume.PresenceFrom > 0.f && resume.PresenceFrom < 1.f) "interrupted sleep"
                        Expect.sequenceEqual after.Matrices priorBones "interrupted sleep retains the exact bone pose"

                        Expect.sequenceEqual
                            after.MorphWeights
                            priorMorphs
                            "interrupted sleep retains the exact expression"

                        let awakening = wake sleeping 0.

                        let at elapsed =
                            evaluator.Evaluate { awakening with Time = elapsed }

                        Expect.equal (at 0.1).MorphWeights[0] 1.f "eyelids hold briefly"
                        Expect.isLessThan (at 0.7).MorphWeights[0] 0.001f "eyes ease open"
                        Expect.isGreaterThan (at 0.95).MorphWeights[0] 0.6f "post-wake settle blink"
                        Expect.isGreaterThan (at 0.64).MorphWeights[2] 0.15f "brief welcoming expression"
                        Expect.equal (at 1.3).MorphWeights[2] 0.f "the smile fades"

                        let authored = SecondaryMotion.load source "authored"
                        Expect.equal authored.Springs.Length 1 "authored hair spring participates in the transition"
                        let wakeFromRest = wake sleeping 0.5

                        for evaluator in [ evaluator; StageRenderer.createAnimator source (Some "authored") ] do
                            let previous = (evaluator.Evaluate sleeping).Matrices |> Array.copy

                            for frame in 1..360 do
                                let time = float frame / 60.

                                let state =
                                    if time < wakeFromRest.PresenceStart then sleeping
                                    elif time < fall.PresenceStart then wakeFromRest
                                    elif time < resume.PresenceStart then fall
                                    else resume

                                let pose = evaluator.Evaluate { state with Time = time }

                                for index in 0 .. pose.Matrices.Length - 1 do
                                    let matrix = pose.Matrices[index]
                                    let rotation = Quaternion.CreateFromRotationMatrix matrix
                                    let prior = Quaternion.CreateFromRotationMatrix previous[index]
                                    let dot = abs (Quaternion.Dot(rotation, prior))

                                    Expect.isTrue
                                        (Single.IsFinite dot && Single.IsFinite(matrix.Translation.Length()))
                                        "finite pose"

                                    Expect.isGreaterThan
                                        dot
                                        (cos 0.02f)
                                        (sprintf "bone %d rotates less than 0.04 radians at frame %d" index frame)

                                Array.Copy(pose.Matrices, previous, previous.Length)

                    testCaseTask "waking after a long park preserves the breathing phase and authored springs"
                    <| fun () ->
                        task {
                            let source =
                                { model with
                                    Bones =
                                        [|
                                            bone "上半身" (Vector3(0.f, 5.f, 0.f)) -1
                                            bone "hair" (Vector3(0.f, 9.f, 0.5f)) 0
                                        |]
                                    RigidBodies =
                                        [|
                                            {
                                                Name = "hair"
                                                Bone = 1
                                                Group = 1uy
                                                CollisionMask = 0xffffus
                                                Shape = 0uy
                                                Size = Vector3(0.15f, 0.f, 0.f)
                                                Position = Vector3(0.f, 8.5f, 0.7f)
                                                Rotation = Vector3.Zero
                                                Mass = 1.f
                                                LinearDamping = 0.5f
                                                AngularDamping = 0.5f
                                                Mode = 1uy
                                            }
                                        |]
                                }

                            let mutable timestamp = 0L
                            let renderer = new FakeRenderer()

                            use view =
                                PmxScenario.Create(
                                    options,
                                    renderer,
                                    ignore,
                                    inactivitySleepSeconds = 0.5,
                                    getTimestamp = (fun () -> Volatile.Read(&timestamp))
                                )

                            view.PublishScenario(80, 20, AvatarInteraction.initial, ClientState.create "/tmp" "main")

                            view.Start()
                            Volatile.Write(&timestamp, 3L * Stopwatch.Frequency)

                            do!
                                Fixtures.eventually 5. "parked pose" (fun () ->
                                    renderer.Count > 0 && (let request = renderer.Request in request.IsSettledSleep))

                            let parked = renderer.Request.State
                            Volatile.Write(&timestamp, 28L * Stopwatch.Frequency)
                            view.NotifyUserActivity()

                            do!
                                Fixtures.eventually 5. "first wake pose" (fun () ->
                                    renderer.Request.State.Presence = AvatarPresence.Awake)

                            let waking = renderer.Request.State
                            Expect.equal waking.Time parked.Time "the first wake sample retains the parked pose time"
                            Expect.equal waking.PresenceStart parked.Time "wake starts in the pose time base"

                            let createAnimator () =
                                StageRenderer.createAnimator source (Some "authored")

                            let animator = createAnimator ()

                            for tick in 0..119 do
                                animator.Evaluate
                                    { parked with
                                        Time = parked.Time - 1. + float tick / 120.
                                    }
                                |> ignore

                            let before = (animator.Evaluate parked).Matrices |> Array.copy
                            let after = (animator.Evaluate waking).Matrices
                            let reset = ((createAnimator ()).Evaluate waking).Matrices

                            let strand (matrices: Matrix4x4 array) =
                                Vector3.TransformNormal(Vector3.UnitY, matrices[1])

                            Expect.isGreaterThan
                                (Vector3.Distance(strand before, strand reset))
                                0.01f
                                "the parked spring carries simulated displacement"

                            Expect.equal after[0] before[0] "chest rotation keeps the same breathing phase"

                            Expect.isLessThan
                                (Vector3.Distance(strand before, strand after))
                                1e-6f
                                "the wake sample keeps the spring displacement"
                        }

                    testCase "missing procedural bindings are skipped and individual eyes follow gaze"
                    <| fun () ->
                        let source =
                            { model with
                                Bones =
                                    [|
                                        bone "頭" Vector3.UnitY -1
                                        bone "左目" (Vector3(0.1f, 1.2f, 0.f)) 0
                                        bone "右目" (Vector3(-0.1f, 1.2f, 0.f)) 0
                                    |]
                            }

                        let evaluator = Animator.Evaluator source

                        let awake =
                            evaluator.Evaluate
                                { Scene.initial with
                                    Gaze = Vector2.One
                                }

                        Expect.notEqual
                            awake.Matrices[1]
                            awake.Matrices[0]
                            "left eye follows gaze without a combined eye bone"

                        Expect.notEqual
                            awake.Matrices[2]
                            awake.Matrices[0]
                            "right eye follows gaze without a combined eye bone"

                        let sleeping =
                            evaluator.Evaluate
                                { Scene.initial with
                                    Presence = AvatarPresence.Sleeping
                                    PresenceStart = -10.
                                }

                        Expect.isEmpty sleeping.MorphWeights "missing morphs are ignored"

                        let gaze matrix =
                            Vector3.TransformNormal(Vector3.UnitZ, matrix)

                        Expect.allEqual
                            (Array.map gaze sleeping.Matrices[1..])
                            (gaze sleeping.Matrices[0])
                            "eyes inherit only the sleeping head rotation"

                    testList
                        "face click"
                        [
                            for initialPresence in [ AvatarPresence.Awake; AvatarPresence.Sleeping ] ->
                                testCaseTask (
                                    sprintf "a face click settles into open-eyed idle from %O" initialPresence
                                )
                                <| fun () ->
                                    task {
                                        let mutable timestamp = 0L

                                        let advance seconds =
                                            Volatile.Write(&timestamp, int64 (seconds * float Stopwatch.Frequency))

                                        use renderer = new FakeRenderer()

                                        let frameReady =
                                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                                        let inactivity =
                                            if initialPresence = AvatarPresence.Sleeping then
                                                Some 3.4
                                            else
                                                None

                                        use view =
                                            PmxScenario.Create(
                                                options,
                                                renderer,
                                                (fun () -> frameReady.TrySetResult() |> ignore),
                                                ?inactivitySleepSeconds = inactivity,
                                                getTimestamp = (fun () -> Volatile.Read(&timestamp))
                                            )

                                        let idle = ClientState.create (Path.GetTempPath()) "main"
                                        let interaction = AvatarInteraction.initial
                                        let evaluator = Animator.Evaluator expressionModel

                                        view.PublishScenario(80, 20, interaction, idle)
                                        view.Start()
                                        do! frameReady.Task.WaitAsync(TimeSpan.FromSeconds 5.)

                                        if initialPresence = AvatarPresence.Sleeping then
                                            advance 3.5

                                            do!
                                                Fixtures.eventually
                                                    5.
                                                    "the idle deadline starts the sleep transition"
                                                    (fun () ->
                                                        renderer.Request.State.Presence = AvatarPresence.Sleeping)

                                            advance 6.

                                            do!
                                                Fixtures.eventually
                                                    5.
                                                    "settled asleep after the idle deadline"
                                                    (fun () ->
                                                        let request = renderer.Request
                                                        request.IsSettledSleep)

                                        Expect.isNone (view.BeforeFrame()) "the initial frame is available for picking"
                                        let initial = renderer.Request.State

                                        Expect.equal
                                            initial.Presence
                                            initialPresence
                                            "the intended initial presence is visible"

                                        let focus =
                                            { new IFocusControl with
                                                member _.FocusNext() = ()
                                                member _.FocusPrevious() = ()
                                                member _.FocusVertical _ = ()
                                                member _.FocusHorizontal _ = ()
                                                member _.Focus _ = ()
                                            }

                                        let bounds =
                                            { Rect.Empty with
                                                Width = 80
                                                Height = 20
                                            }

                                        let bindings = Bindings(focus, bounds)

                                        let actions = ResizeArray<ClientAction>()

                                        let stage =
                                            view.RenderBackdrop(
                                                80,
                                                20,
                                                interaction,
                                                actions.Add,
                                                ignore,
                                                TerminalTheme.createForBackground None
                                            )

                                        stage.Configure |> List.iter (fun configure -> configure bindings)

                                        let face =
                                            {
                                                Column = 60
                                                Row = 3
                                                LocalColumn = 60
                                                LocalRow = 3
                                                Bounds = bounds
                                                Button = MouseButton.Left
                                                Modifiers = Modifiers.None
                                                ClickCount = 1
                                            }

                                        bindings.Click.Value
                                            { face with
                                                Column = 2
                                                LocalColumn = 2
                                            }

                                        Expect.sequenceEqual
                                            actions
                                            [ ClientAction.FocusRegion FocusRegion.Composer ]
                                            "blank PMX cell returns focus"

                                        actions.Clear()
                                        bindings.Click.Value face
                                        view.NotifyUserActivity()
                                        let clickedAt = Volatile.Read(&timestamp)
                                        advance (float clickedAt / float Stopwatch.Frequency + 0.2)
                                        Expect.isEmpty actions "face click stays on the stage"

                                        do!
                                            Fixtures.eventually 5. "nod with glance toward the face click" (fun () ->
                                                let state = renderer.Request.State

                                                state.Action = Action.Nod
                                                && state.Time > state.ActionStart
                                                && state.Gaze.X > 0.1f
                                                && state.Gaze.Y > 0.1f)

                                        let reacting = renderer.Request.State
                                        Expect.equal reacting.Presence AvatarPresence.Awake "clicking wakes the avatar"
                                        Expect.isTrue renderer.Request.MotionActive "the nod requests active pacing"

                                        Expect.equal
                                            reacting.Expression
                                            initial.Expression
                                            "the baseline expression stays neutral"

                                        if initialPresence = AvatarPresence.Sleeping then
                                            let blend =
                                                AvatarPresence.sleepWeight
                                                    { initial with
                                                        Time = reacting.PresenceStart
                                                    }

                                            Expect.equal
                                                reacting.PresenceFrom
                                                blend
                                                "the wake starts from the sleeping blend"

                                        let reaction = (evaluator.Evaluate reacting).MorphWeights
                                        Expect.isGreaterThan reaction[2] 0.f "the nod carries a smile"
                                        Expect.equal reaction[1] 0.f "the nod uses an open-eyed smile"

                                        advance (float clickedAt / float Stopwatch.Frequency + 2.7)
                                        let mutable settled = reacting

                                        do!
                                            Fixtures.eventually 5. "open-eyed idle without another UI update" (fun () ->
                                                settled <- renderer.Request.State

                                                settled.Action = Action.Idle
                                                && (evaluator.Evaluate settled).MorphWeights[0] < 0.05f)

                                        Expect.isLessThan
                                            (settled.Time - reacting.ActionStart)
                                            3.
                                            "the eyes are open within three seconds"

                                        Expect.equal
                                            settled.Presence
                                            AvatarPresence.Awake
                                            "the avatar stays awake after the nod"

                                        Expect.equal
                                            settled.Expression
                                            initial.Expression
                                            "the idle expression is restored"

                                        Expect.equal settled.Gaze initial.Gaze "the gaze returns to the baseline"
                                        let idleWeights = (evaluator.Evaluate settled).MorphWeights
                                        Expect.equal idleWeights[1] 0.f "there is no closed-eye smile after the nod"
                                        Expect.equal idleWeights[2] 0.f "the temporary smile has faded"

                                        let nextBlink = 4.7 * ceil (settled.Time / 4.7) + 4.56

                                        let blinkWeights =
                                            (evaluator.Evaluate { settled with Time = nextBlink }).MorphWeights

                                        Expect.isGreaterThan blinkWeights[0] 0.99f "normal blinking resumes"
                                    }
                        ]

                    testCaseTask "an idle view starts awake and wakes from the exact current blend"
                    <| fun () ->
                        task {
                            use renderer = new FakeRenderer()

                            use view =
                                PmxScenario.Create(options, renderer, ignore, inactivitySleepSeconds = 0.4)

                            let idle = ClientState.create (Path.GetTempPath()) "main"
                            let interaction = AvatarInteraction.initial
                            view.PublishScenario(80, 20, interaction, idle)
                            view.Start()
                            do! Fixtures.eventually 5. "initial animated frame" (fun () -> renderer.Count > 0)
                            let first = renderer.Request.State
                            Expect.equal first.Presence AvatarPresence.Awake "idle startup is awake"
                            Expect.equal first.PresenceFrom 0.f "startup is fully awake"

                            do!
                                Fixtures.eventually 5. "automatic sleep without further UI publications" (fun () ->
                                    let scene = renderer.Request.State

                                    scene.Presence = AvatarPresence.Sleeping
                                    && AvatarPresence.sleepWeight scene > 0.07f)

                            for focused in [ false; true ] do
                                let before = renderer.Request.State.Time
                                view.PublishScenario(80, 20, interaction, { idle with windowFocused = focused })

                                do!
                                    Fixtures.eventually 5. "focus leaves sleeping motion running" (fun () ->
                                        renderer.Request.State.Time > before)

                                Expect.equal renderer.Request.State.Presence AvatarPresence.Sleeping "focus cannot wake"

                            let falling = renderer.Request.State
                            view.NotifyUserActivity()

                            do!
                                Fixtures.eventually 5. "interrupted sleep frame" (fun () ->
                                    renderer.Request.State.Presence = AvatarPresence.Awake)

                            let resumed = renderer.Request.State

                            let expected =
                                AvatarPresence.sleepWeight
                                    { falling with
                                        Time = resumed.PresenceStart
                                    }

                            Expect.isTrue (expected > 0.f && expected < 1.f) "wake occurred while falling asleep"

                            Expect.equal
                                resumed.PresenceFrom
                                expected
                                "wake samples the falling pose at the animation timestamp"
                        }

                    testCaseTask "active choreography or a draft starts the view awake"
                    <| fun () ->
                        task {
                            let idle = ClientState.create (Path.GetTempPath()) "main"

                            let update event =
                                ClientTransition.update 0L event idle |> fst

                            let draft = update (ClientEvent.Act(ClientAction.InsertComposerText "draft"))

                            let panel =
                                update (ClientEvent.Act(ClientAction.OpenAvatarSettings AvatarSettingField.Model))

                            let streaming =
                                update (
                                    ClientEvent.Received(
                                        ServerFrame.Event(HostEvent.Delta("main", None, false, "hello"))
                                    )
                                )

                            let observation, _ =
                                AvatarDirectorFixture.observe 0. 0 0. 30. streaming AvatarDirectorFixture.initial

                            Expect.isTrue observation.IsStreaming "streaming fixture"

                            for snapshot in [ draft; panel; streaming ] do
                                use renderer = new FakeRenderer()

                                use view =
                                    PmxScenario.Create(options, renderer, ignore, inactivitySleepSeconds = 0.)

                                let interaction = AvatarInteraction.initial
                                view.PublishScenario(80, 20, interaction, snapshot)
                                view.Start()
                                do! Fixtures.eventually 5. "active startup frame" (fun () -> renderer.Count > 0)
                                let scene = renderer.Request.State

                                Expect.equal
                                    scene.Presence
                                    AvatarPresence.Awake
                                    "active UI starts awake even with zero idle time"

                                Expect.equal
                                    scene.PresenceFrom
                                    0.f
                                    "a client with ongoing activity has no wake transition"
                        }

                    testCase "the PMX backdrop requires a supported 20 by 6 or larger viewport"
                    <| fun () ->
                        Expect.isTrue (TerminalLayout.pmxBackdropActive 20 6) "inclusive minimum"
                        Expect.isFalse (TerminalLayout.pmxBackdropActive 19 6) "width minimum"
                        Expect.isFalse (TerminalLayout.pmxBackdropActive 20 5) "height minimum"
                        Expect.isFalse (TerminalLayout.pmxBackdropActive 513 512) "bounded pixel budget"

                    testCase "group morphs bone morphs translation grants and bounded CCD IK evaluate deterministically"
                    <| fun () ->
                        let ikChain =
                            {
                                Target = 2
                                LoopCount = 40
                                LimitAngle = 0.5f
                                Links =
                                    [|
                                        {
                                            Bone = 1
                                            HasLimits = true
                                            MinimumAngle = Vector3(-2.2f, 0.f, 0.f)
                                            MaximumAngle = Vector3(0.f, 0.f, 0.f)
                                        }
                                        {
                                            Bone = 0
                                            HasLimits = false
                                            MinimumAngle = Vector3.Zero
                                            MaximumAngle = Vector3.Zero
                                        }
                                    |]
                            }

                        let bones =
                            [|
                                Bone.simple "hip" Vector3.Zero -1
                                Bone.simple "knee" (Vector3(0.f, 1.f, 0.f)) 0
                                Bone.simple "ankle" (Vector3(0.f, 2.f, 0.f)) 1
                                { Bone.simple "ikTarget" (Vector3(0.f, 2.f, 0.f)) -1 with
                                    Ik = Some ikChain
                                }
                                { Bone.simple "follower" (Vector3(1.f, 0.f, 0.f)) -1 with
                                    TranslationSource = 3
                                    TranslationWeight = 0.5f
                                }
                            |]

                        let moveTargetMorph =
                            { Morph.vertex "pullIk" [||] with
                                Data =
                                    MorphData.Bone
                                        [|
                                            {
                                                Bone = 3
                                                Translation = Vector3(0.f, -0.5f, 0.4f)
                                                Rotation = Quaternion.Identity
                                            }
                                        |]
                            }

                        let groupMorph =
                            { Morph.vertex "笑い" [||] with
                                Data = MorphData.Group [| struct (0, 1.f) |]
                            }

                        let source =
                            { model with
                                Bones = bones
                                Morphs = [| moveTargetMorph; groupMorph |]
                            }

                        let restPose = (Animator.Evaluator source).Evaluate Scene.initial
                        Expect.equal restPose.MorphWeights[0] 0.f "group morph inactive in neutral state"

                        let pose = (authoredMorph source 1).Evaluate Scene.initial

                        Expect.isGreaterThan pose.MorphWeights[0] 0.5f "group morph expands child bone morph weight"
                        let kneeWorld = Vector3.Transform(Vector3(0.f, 1.f, 0.f), pose.Matrices[1])
                        let ankleWorld = Vector3.Transform(Vector3(0.f, 2.f, 0.f), pose.Matrices[2])
                        let targetWorld = Vector3.Transform(Vector3(0.f, 2.f, 0.f), pose.Matrices[3])

                        Expect.isLessThan
                            (Vector3.Distance(ankleWorld, targetWorld))
                            0.05f
                            "CCD IK pulls effector to displaced goal"

                        Expect.isGreaterThan
                            kneeWorld.Z
                            0.05f
                            "knee joint limit bends knee forward while hip compensates"

                        let followerWorld = Vector3.Transform(Vector3(1.f, 0.f, 0.f), pose.Matrices[4])
                        Expect.isGreaterThan followerWorld.Z 0.1f "translation grant propagates partial displacement"
                    testCase "PMX leg knees stay continuous through a lower-body sway cycle"
                    <| fun () ->
                        let limitedKnee =
                            {
                                Bone = 2
                                HasLimits = true
                                MinimumAngle = Vector3(-MathF.PI, 0.f, 0.f)
                                MaximumAngle = Vector3.Zero
                            }

                        for kneeZ in [ 0.f; -0.05f ] do
                            let hip = Vector3(1.f, 8.f, 0.f)
                            let knee = Vector3(1.f, 4.f, kneeZ)
                            let foot = Vector3(1.f, 0.f, 0.f)

                            let chain =
                                {
                                    Target = 3
                                    LoopCount = 40
                                    LimitAngle = 0.5f
                                    Links =
                                        [|
                                            limitedKnee
                                            { limitedKnee with
                                                Bone = 1
                                                HasLimits = false
                                            }
                                        |]
                                }

                            let source =
                                { model with
                                    Bones =
                                        [|
                                            Bone.simple "下半身" (Vector3(0.f, 8.f, 0.f)) -1
                                            Bone.simple "左足" hip 0
                                            Bone.simple "左ひざ" knee 1
                                            Bone.simple "左足首" foot 2
                                            { Bone.simple "左足ＩＫ" foot -1 with
                                                Ik = Some chain
                                            }
                                        |]
                                    Morphs = [||]
                                }

                            let evaluator = Animator.Evaluator source
                            let samples = int (ceil (2. * Math.PI / 0.72 * 60.))

                            let knees =
                                Array.init (samples + 1) (fun sample ->
                                    let pose =
                                        evaluator.Evaluate
                                            { Scene.initial with
                                                Time = float sample / 60.
                                            }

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
                            {
                                Bone = bone
                                HasLimits = hasLimits
                                MinimumAngle = minAngle
                                MaximumAngle = Vector3.Zero
                            }

                        let chain =
                            {
                                Target = 3
                                LoopCount = 160
                                LimitAngle = 0.5f
                                Links =
                                    [|
                                        link 2 true (Vector3(-MathF.PI, 0.f, 0.f))
                                        link 1 false Vector3.Zero
                                        link 0 true Vector3.Zero
                                    |]
                            }

                        let evaluate loops =
                            let source =
                                { model with
                                    Bones =
                                        [|
                                            Bone.simple "root" Vector3.Zero -1
                                            Bone.simple "hip" Vector3.Zero 0
                                            Bone.simple "knee" knee 1
                                            Bone.simple "ankle" foot 2
                                            { Bone.simple "target" goal -1 with
                                                Ik = Some { chain with LoopCount = loops }
                                            }
                                        |]
                                    Morphs = [||]
                                }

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
                                Data =
                                    MorphData.Bone
                                        [|
                                            {
                                                Bone = 0
                                                Translation = Vector3.Zero
                                                Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 4.f)
                                            }
                                        |]
                            }

                        let group =
                            { Morph.vertex "笑い" [||] with
                                Data = MorphData.Group [| struct (0, 2.f) |]
                            }

                        let source =
                            { model with
                                Bones = [| Bone.simple "root" Vector3.Zero -1 |]
                                Morphs = [| rotation; group |]
                            }

                        let pose = (authoredMorph source 1).Evaluate Scene.initial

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
                                    [|
                                        bone "root" Vector3.Zero -1
                                        bone "upperStrand" Vector3.Zero 0
                                        bone "lowerStrand" (Vector3(1.5f, 0.f, 0.f)) 1
                                    |]
                                RigidBodies =
                                    [|
                                        {
                                            Name = "shoulderCollider"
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
                                            Mode = 0uy
                                        }
                                        {
                                            Name = "strand1"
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
                                            Mode = 1uy
                                        }
                                        {
                                            Name = "strand2"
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
                                            Mode = 1uy
                                        }
                                    |]
                                Joints =
                                    [|
                                        {
                                            Name = "j1"
                                            BodyA = 0
                                            BodyB = 1
                                            Position = Vector3.Zero
                                            Rotation = Vector3.Zero
                                            RotationMin = Vector3(-0.7f, -0.7f, -0.7f)
                                            RotationMax = Vector3(0.7f, 0.7f, 0.7f)
                                            SpringRotation = Vector3(30.f, 30.f, 30.f)
                                        }
                                        {
                                            Name = "j2"
                                            BodyA = 1
                                            BodyB = 2
                                            Position = Vector3(1.5f, 0.f, 0.f)
                                            Rotation = Vector3.Zero
                                            RotationMin = Vector3(-0.8f, -0.8f, -0.8f)
                                            RotationMax = Vector3(0.8f, 0.8f, 0.8f)
                                            SpringRotation = Vector3(25.f, 25.f, 25.f)
                                        }
                                    |]
                            }

                        let authored = SecondaryMotion.load source "authored"
                        Expect.equal authored.Springs.Length 2 "two chained dynamic rigid bodies converted"
                        Expect.equal authored.Colliders.Length 1 "kinematic rigid body converted to collider"
                        let evaluator = StageRenderer.createAnimator source (Some "authored")
                        let sphereCenter = Vector3(0.85f, -0.32f, 0.f)

                        for step in 0..240 do
                            let pose =
                                evaluator.Evaluate
                                    { Scene.initial with
                                        Time = float step / 120.
                                    }

                            let midPoint = Vector3.Transform(Vector3(0.85f, 0.f, 0.f), pose.Matrices[1])

                            Expect.isGreaterThan
                                (Vector3.Distance(midPoint, sphereCenter))
                                0.38f
                                "mid-link segment stays outside shoulder sphere"

                        let settled = evaluator.Evaluate { Scene.initial with Time = 2. }
                        let baseline = (StageRenderer.createAnimator source None).Evaluate Scene.initial
                        Expect.notEqual settled.Matrices[1] baseline.Matrices[1] "authored spring rotates the strand"

                    testCase "authored stage motion leaves the primary pose intact without rigid bodies"
                    <| fun () ->
                        let source =
                            { expressionModel with
                                Bones = [| bone "上半身" Vector3.UnitY -1 |]
                            }

                        let authored = SecondaryMotion.fromModel source
                        Expect.isEmpty authored.Springs "no bone springs"
                        Expect.isEmpty authored.Colliders "no colliders"

                        let live = StageRenderer.createAnimator source (Some "authored")
                        let primary = StageRenderer.createAnimator source None

                        for time in [ 0.; 0.1; 1.3; 0. ] do
                            let state = { Scene.initial with Time = time }
                            let expected = primary.Evaluate state
                            let actual = live.Evaluate state
                            Expect.sequenceEqual actual.Matrices expected.Matrices "breathing pose is preserved"
                            Expect.sequenceEqual actual.MorphWeights expected.MorphWeights "expression is preserved"

                    testCase "Kitty graphics frames round-trip over worker protocol and clear under modal scrims"
                    <| fun () ->
                        let payload =
                            Convert.ToBase64String([| 137uy; 80uy; 78uy; 71uy; 13uy; 10uy; 26uy; 10uy |])

                        use frame = graphicsFixture 2 1 GraphicsFormat.KittyPng payload

                        for i in 0..1 do
                            frame.Buffer[i * 5] <- 0x2580u
                            frame.Buffer[i * 5 + 1] <- 0x112233u
                            frame.Buffer[i * 5 + 2] <- 0x070b10u
                            frame.Buffer[i * 5 + 3] <- uint32 (i + 1)
                            frame.Buffer[i * 5 + 4] <- BitConverter.SingleToUInt32Bits 1.5f

                        use decoded = roundTripFrame frame
                        Expect.equal decoded.GraphicsFormat GraphicsFormat.KittyPng "PNG format preserved"
                        Expect.equal (graphicsText decoded) (Some payload) "PNG base64 payload preserved"
                        let image = TerminalFrame.Image decoded
                        let struct (hitMat, hitY) = image.Hit(1, 0)
                        Expect.equal (hitMat, hitY) (1, 1.5f) "cell hit-testing survives alongside Kitty graphics"

                        let buf1 = CellBuffer(10, 4)

                        let painter1 =
                            Painter(
                                buf1,
                                { X = 2; Y = 1; Width = 2; Height = 1 },
                                { X = 0; Y = 0; Width = 10; Height = 4 }
                            )

                        image.Draw(painter1, enableGraphics = true)

                        Expect.equal
                            buf1[painter1.Bounds.X, painter1.Bounds.Y]
                            Cell.blank
                            "graphics leave transparent cells"

                        let frame1 =
                            {
                                Cells = buf1
                                Cursor = ValueNone
                                CursorColor = Default
                            }

                        let rendered1 = FrameOutput.render OutputOptions.Conservative ValueNone frame1

                        Expect.stringContains
                            rendered1
                            "\u001b_Ga=T,f=100,i=42,p=1,c=2,r=1,z=-1,C=1,q=2,m=0;"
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

                        bigPainter.PlaceGraphics(
                            42,
                            0,
                            0,
                            4,
                            2,
                            Ascii(Text.Encoding.ASCII.GetBytes bigBase64),
                            GraphicsFormat.KittyPng
                        )

                        let syncOpts =
                            { OutputOptions.Conservative with
                                SynchronizedOutput = true
                            }

                        let bigRendered =
                            FrameOutput.render
                                syncOpts
                                ValueNone
                                {
                                    Cells = bigBuf
                                    CursorColor = Default
                                    Cursor = ValueSome(struct (1, 0))
                                }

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
                            Painter(
                                buf2,
                                { X = 2; Y = 1; Width = 2; Height = 1 },
                                { X = 0; Y = 0; Width = 10; Height = 4 }
                            )

                        image.Draw(painter2)
                        buf2.Dim(Rgb(0uy, 0uy, 0uy), 0.5)

                        let frame2 =
                            {
                                Cells = buf2
                                Cursor = ValueNone
                                CursorColor = Default
                            }

                        let rendered2 =
                            FrameOutput.render OutputOptions.Conservative (ValueSome frame1) frame2

                        Expect.stringContains
                            rendered2
                            "\u001b_Ga=d,d=i,i=42,q=2\u001b\\"
                            "modal scrim deletes hardware overlay"

                        // Resizing the terminal (changing dimensions without active graphics) also deletes stale Kitty overlays.
                        let resizedBuf = CellBuffer(8, 3)

                        let resizedFrame =
                            {
                                Cells = resizedBuf
                                CursorColor = Default
                                Cursor = ValueNone
                            }

                        let renderedResize =
                            FrameOutput.render OutputOptions.Conservative (ValueSome frame1) resizedFrame

                        Expect.stringContains
                            renderedResize
                            "\u001b_Ga=d,d=i,i=42,q=2\u001b\\"
                            "terminal resize deletes lingering Kitty placement"
                    testCase "Graphics output covers cells at their pixel size within the pixel cap"
                    <| fun () ->
                        Expect.equal
                            (GpuRaster.graphicsOutputSize 4 2 10 20)
                            (40, 40)
                            "cell pixel size is used directly"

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
                        let samples = Array.zeroCreate<uint32>(srcW * srcH * 2)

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

                        let struct (utf8Buf, utf8Len) =
                            encoder.EncodeUtf8 Int32.MaxValue srcW srcH samples |> ValueOption.get

                        let bounded = encoder.EncodeUtf8 (utf8Len - 1) srcW srcH samples
                        Expect.isTrue bounded.IsNone "an encoder whose output will not fit returns no payload"

                        let struct (exact, exactLength) =
                            encoder.EncodeUtf8 utf8Len srcW srcH samples |> ValueOption.get

                        try
                            Expect.equal exactLength utf8Len "the exact budget succeeds after a refused frame"

                            Expect.isTrue
                                (exact.AsSpan(0, exactLength).SequenceEqual(utf8Buf.AsSpan(0, utf8Len)))
                                "bounded encoding preserves bytes"
                        finally
                            System.Buffers.ArrayPool<byte>.Shared.Return exact


                        use frame = new CellFrame(cols, rows, graphicsFormat = GraphicsFormat.SixelDcs)
                        frame.SetGraphicsUtf8(utf8Buf, utf8Len)

                        for i in 0 .. cols * rows - 1 do
                            frame.Buffer[i * 5] <- 0x2580u
                            frame.Buffer[i * 5 + 1] <- 0x99aabbu
                            frame.Buffer[i * 5 + 2] <- 0x070b10u
                            frame.Buffer[i * 5 + 3] <- 2u
                            frame.Buffer[i * 5 + 4] <- BitConverter.SingleToUInt32Bits 4.25f

                        Expect.equal frame.GraphicsFormat GraphicsFormat.SixelDcs "Sixel format preserved"
                        Expect.isSome (graphicsText frame) "Sixel payload preserved"
                        let sixelText = (graphicsText frame).Value

                        Expect.stringStarts
                            sixelText
                            "\u001bP0;1;0q\"1;1;40;40#"
                            "DCS header specifies P2=1 and 40x40 raster attributes"

                        Expect.isTrue (sixelText.EndsWith("\u001b\\", StringComparison.Ordinal)) "Sixel ends with ST"

                        Expect.isFalse
                            (sixelText.EndsWith("-\u001b\\", StringComparison.Ordinal))
                            "no trailing graphics LF"

                        Expect.stringContains sixelText "!" "RLE compression active"

                        let struct (decW, decH, rgb) = decodeSixel sixelText
                        Expect.equal (decW, decH) (40, 40) "decoded raster matches 4x2 cells at 10x20 px"
                        let centerIdx = (20 * decW + 20) * 3

                        Expect.isTrue
                            (abs (int rgb[centerIdx] - 99) <= 8
                             && abs (int rgb[centerIdx + 1] - 224) <= 8
                             && abs (int rgb[centerIdx + 2] - 200) <= 8)
                            "median-cut preserves saturated cyan feature accurately"


                        use decoded = roundTripFrame frame
                        Expect.equal decoded.GraphicsFormat GraphicsFormat.SixelDcs "Sixel format preserved across IPC"
                        Expect.equal (graphicsText decoded) (Some sixelText) "Sixel payload preserved across IPC"
                        let image = TerminalFrame.Image decoded
                        let struct (hitMat, hitY) = image.Hit(2, 1)
                        Expect.equal (hitMat, hitY) (1, 4.25f) "cell hit-testing survives alongside Sixel graphics"

                        // Bottom-touching placement (Row = 2, Rows = 2 on Height = 4) wraps DCS in ?8452h/?8452l and erases cleanly via cell repaint.
                        let buf1 = CellBuffer(10, 4)

                        let painter1 =
                            Painter(
                                buf1,
                                {
                                    X = 1
                                    Y = 2
                                    Width = cols
                                    Height = rows
                                },
                                { X = 0; Y = 0; Width = 10; Height = 4 }
                            )

                        image.Draw(painter1, enableGraphics = true)

                        Expect.equal
                            buf1[painter1.Bounds.X, painter1.Bounds.Y]
                            Cell.blank
                            "graphics leave transparent cells"

                        let frame1 =
                            {
                                Cells = buf1
                                Cursor = ValueNone
                                CursorColor = Default
                            }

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
                            "the graphics layer leaves its cells blank"

                        let buf2 = CellBuffer(10, 4)

                        let painter2 =
                            Painter(
                                buf2,
                                {
                                    X = 1
                                    Y = 2
                                    Width = cols
                                    Height = rows
                                },
                                { X = 0; Y = 0; Width = 10; Height = 4 }
                            )

                        image.Draw(painter2)
                        buf2.Dim(Rgb(0uy, 0uy, 0uy), 0.5)

                        let frame2 =
                            {
                                Cells = buf2
                                Cursor = ValueNone
                                CursorColor = Default
                            }

                        let rendered2 =
                            FrameOutput.render OutputOptions.Conservative (ValueSome frame1) frame2

                        Expect.isFalse
                            (rendered2.Contains("\u001b_G", StringComparison.Ordinal))
                            "scrim removal emits no Kitty APC"

                        Expect.stringContains rendered2 "▀▀▀▀" "uncovered cells repaint to erase Sixel bitmap"
                ]
            testList
                "integration"
                [
                    testCaseTask "PMX zero-angle IK links remain locked and invalid bounds stay disabled"
                    <| fun () ->
                        Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
                            task {
                                let path = Path.Combine(root, "locked.pmx")

                                let load lo hi =
                                    writePmxFixtureWithIk [] None (Some(lo, hi)) false path [ 3 ] [] []
                                    (Model.load path).Bones[0].Ik.Value.Links[0]

                                let locked = load Vector3.Zero Vector3.Zero
                                Expect.isTrue locked.HasLimits "an authored zero range is a lock"
                                let reversed = load Vector3.One -Vector3.One
                                Expect.isTrue reversed.HasLimits "finite reversed bounds retain limits"
                                Expect.equal reversed.MinimumAngle -Vector3.One "reversed minimum is normalized"
                                Expect.equal reversed.MaximumAngle Vector3.One "reversed maximum is normalized"
                                let invalid = load (Vector3(Single.NaN, 0.f, 0.f)) Vector3.One
                                Expect.isFalse invalid.HasLimits "nonfinite bounds disable limits"

                                let evaluate link =
                                    let source =
                                        { model with
                                            Bones =
                                                [|
                                                    Bone.simple "joint" Vector3.Zero -1
                                                    Bone.simple "effector" Vector3.UnitY 0
                                                    { Bone.simple "goal" Vector3.UnitX -1 with
                                                        Ik =
                                                            Some
                                                                {
                                                                    Target = 1
                                                                    LoopCount = 40
                                                                    LimitAngle = 0.5f
                                                                    Links = [| link |]
                                                                }
                                                    }
                                                |]
                                            Morphs = [||]
                                        }

                                    let pose = (Animator.Evaluator source).Evaluate Scene.initial
                                    Vector3.Transform(Vector3.UnitY, pose.Matrices[1])

                                Expect.isLessThan
                                    (Vector3.Distance(evaluate locked, Vector3.UnitY))
                                    0.0001f
                                    "locked link cannot rotate during CCD"

                                Expect.isLessThan
                                    (Vector3.Distance(evaluate { locked with HasLimits = false }, Vector3.UnitX))
                                    0.01f
                                    "unlocked control reaches the target"
                            })

                    testCaseTask "authored stage motion uses rigid bodies loaded from PMX"
                    <| fun () ->
                        Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
                            task {
                                let path = Path.Combine(root, "rig.pmx")
                                writePmxFixture [ 0 ] None path [ 3 ] [] []
                                let minimal = Model.load path

                                do
                                    use writer = new BinaryWriter(File.Open(path, FileMode.Append))
                                    writer.Write 1 // Rigid body count.
                                    writer.Write 0 // Local name length.
                                    writer.Write 0 // Universal name length.
                                    writer.Write 0 // Attached bone.
                                    writer.Write 1uy // Collision group.
                                    writer.Write 0xffffus
                                    writer.Write 0uy // Sphere.

                                    for value in
                                        [
                                            0.1f
                                            0.1f
                                            0.1f // Size.
                                            0.35f
                                            0.f
                                            0.f // Position.
                                            0.f
                                            0.f
                                            0.f // Rotation.
                                            1.f
                                            0.5f
                                            0.5f
                                            0.f
                                            0.f
                                        ] do
                                        writer.Write value

                                    writer.Write 1uy // Dynamic body.
                                    writer.Write 0 // Joint count.

                                let authored = Model.load path

                                let measure model motion =
                                    let evaluator = StageRenderer.createAnimator model motion
                                    evaluator.Evaluate Scene.initial |> ignore
                                    (evaluator.Evaluate { Scene.initial with Time = 0.2 }).Matrices[0]

                                let defaultPose = measure minimal None

                                Expect.equal
                                    (measure minimal (Some "authored"))
                                    defaultPose
                                    "missing bodies preserve the pose"

                                Expect.equal
                                    (measure authored None)
                                    defaultPose
                                    "the offline default preserves the pose"

                                Expect.notEqual
                                    (measure authored (Some "authored"))
                                    defaultPose
                                    "the authored body moves the bone"
                            })
                    testCaseTask "PMX retains SDEF control points and rejects nonfinite controls"
                    <| fun () ->
                        task {
                            do!
                                Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
                                    task {
                                        let path = Path.Combine(root, "sdef.pmx")

                                        let control =
                                            {
                                                Center = Vector3(1.f, 2.f, 3.f)
                                                Radius0 = Vector3(4.f, 5.f, 6.f)
                                                Radius1 = Vector3(7.f, 8.f, 9.f)
                                            }

                                        writePmxWithSdef (Some control) path [ 3 ] [] []
                                        let loaded = Model.load path

                                        Expect.equal
                                            loaded.Vertices[0].Sdef
                                            (Some control)
                                            "no skipped deformation data"

                                        Expect.equal
                                            loaded.Vertices[0].Weights
                                            [| 0.6f; 1.f - 0.6f |]
                                            "SDEF weight retained"

                                        writePmxWithSdef
                                            (Some
                                                { control with
                                                    Center = Vector3(Single.NaN, 0.f, 0.f)
                                                })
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
                        Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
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
                                Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
                                    task {
                                        let modelPath = Path.Combine(root, "fixture.pmx")
                                        writePmx modelPath [ 3; 0 ] [] None
                                        let loaded = Model.load modelPath

                                        let digest =
                                            Convert.ToHexString(
                                                System.Security.Cryptography.SHA256.HashData(
                                                    File.ReadAllBytes modelPath
                                                )
                                            )

                                        Expect.equal
                                            loaded.SourceSha256
                                            (Some digest)
                                            "fingerprint describes admitted PMX bytes"

                                        let profilePath = Path.Combine(root, "materials.json")

                                        let lighting =
                                            (TestJson.objectValue
                                                [
                                                    "direction", box ([| -0.3f; 0.5f; -0.8f |])
                                                    "key", box (1.2f)
                                                    "fill", box (0.3f)
                                                    "rim", box (0.1f)
                                                    "shadow", box (0.6f)
                                                    "exposure", box (1.f)
                                                ])

                                        let json =
                                            TestJson.text (
                                                TestJson.objectValue
                                                    [
                                                        "model", box (loaded.Name)
                                                        "modelSha256", box (digest)
                                                        "lighting", box (lighting)
                                                        "materials",
                                                        box (
                                                            [|
                                                                (JsonElement.Parse
                                                                    """{"index":0,"name":"material","role":"face"}""")
                                                                (JsonElement.Parse
                                                                    """{"index":1,"name":"material","role":"hair"}""")
                                                            |]
                                                        )
                                                    ]
                                            )

                                        File.WriteAllText(profilePath, json)

                                        let texturePath = Path.Combine(root, "normal.bmp")

                                        let checkTexture detail =
                                            let withMap =
                                                json.Replace(
                                                    "\"role\":\"face\"",
                                                    "\"role\":\"face\",\"normalMap\":\"normal.bmp\"",
                                                    StringComparison.Ordinal
                                                )

                                            File.WriteAllText(profilePath, withMap)

                                            match MaterialProfile.tryLoad loaded (Some profilePath) with
                                            | Error error ->
                                                Expect.stringContains
                                                    error
                                                    "normalMap"
                                                    "the invalid texture field is named"

                                                Expect.stringContains error detail "the texture rejection is explained"
                                            | Ok _ -> failtest "invalid texture loaded"

                                        checkTexture "normal.bmp"
                                        File.WriteAllBytes(texturePath, [| 0uy; 1uy |])
                                        checkTexture "Unsupported or invalid"

                                        writeTwoPixelBmp texturePath

                                        do
                                            use texture = File.OpenWrite texturePath
                                            texture.Position <- 18L
                                            use writer = new BinaryWriter(texture)
                                            writer.Write 4097

                                        checkTexture "dimensions exceed"

                                        do
                                            use texture = File.OpenWrite texturePath
                                            texture.SetLength(128L * 1024L * 1024L + 1L)

                                        checkTexture "exceeds 128 MiB"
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

                                        Expect.equal
                                            settings.Materials[0].Toon
                                            (Array.zeroCreate 8)
                                            "Toon defaults off"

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

                                        reject
                                            "wrong model fingerprint"
                                            (json.Replace(digest, String.replicate 64 "0"))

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

                                        reject
                                            "unknown role"
                                            (json.Replace("\"role\":\"face\"", "\"role\":\"unknown\""))

                                        for band in
                                            [
                                                "null"
                                                "{}"
                                                "{\"shadeColor\":[0.8,0.6]}"
                                                "{\"shadeColor\":[0.8,-0.1,0.6]}"
                                                "{\"shadeColor\":[0.8,1.1,0.6]}"
                                                "{\"shadeColor\":[0.8,0.6,0.7],\"shift\":1.01}"
                                                "{\"shadeColor\":[0.8,0.6,0.7],\"shift\":-1.01}"
                                                "{\"shadeColor\":[0.8,0.6,0.7],\"softness\":-0.1}"
                                                "{\"shadeColor\":[0.8,0.6,0.7],\"weight\":1.1}"
                                                "{\"shadeColor\":[0.8,0.6,0.7],\"weight\":1,\"weight\":0}"
                                                "{\"shadeColor\":[0.8,0.6,0.7],\"extra\":0}"
                                            ] do
                                            reject
                                                "invalid Toon controls"
                                                (json.Replace(
                                                    "\"role\":\"face\"",
                                                    "\"role\":\"face\",\"toon\":" + band
                                                ))

                                        for fields in
                                            [
                                                "\"paintColor\":[0.2,0.3]"
                                                "\"paintColor\":[0.2,0.3,1.1]"
                                                "\"paintColor\":[0.2,0.3,0.4],\"paintWeight\":-0.1"
                                                "\"paintColor\":[0.2,0.3,0.4],\"paintWeight\":1.1"
                                                "\"paintWeight\":0.5"
                                            ] do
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
                                            [
                                                "reflection", "-0.1"
                                                "reflection", "4.1"
                                                "sourceRadius", "-0.1"
                                                "sourceRadius", "0.36"
                                            ] do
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
                                            TestJson.text (
                                                TestJson.objectValue
                                                    [
                                                        "model", box (loaded.Name)
                                                        "modelSha256", box (digest)
                                                        "lighting", box (lighting)
                                                        "materials",
                                                        box (
                                                            (TestJson.objectValue
                                                                [
                                                                    "material",
                                                                    box (
                                                                        (TestJson.objectValue
                                                                            [
                                                                                "roughness", box (0.4f)
                                                                                "metalness", box (0.f)
                                                                                "reflectance", box (0.03f)
                                                                                "wrap", box (0.2f)
                                                                                "authoredBlend", box (0.25f)
                                                                            ])
                                                                    )
                                                                ])
                                                        )
                                                    ]
                                            )

                                        return reject "materials require an indexed array" namedMaterials
                                    })

                        }
                    testCaseTask "texture decoding preserves RGBA and rejects oversized dimensions before decoding"
                    <| fun () ->
                        task {
                            do!
                                Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
                                    task {
                                        let path = Path.Combine(root, "two-pixels.bmp")
                                        writeTwoPixelBmp path
                                        let budget = TextureBudget()
                                        let image = TextureImage.load budget 8192 path
                                        Expect.equal (image.Width, image.Height) (2, 1) "dimensions"
                                        Expect.equal image.PixelCount 2 "pixel count"
                                        Expect.equal image[0, 0] (Rgba32(255uy, 0uy, 0uy, 255uy)) "red pixel"
                                        Expect.equal image[1, 0] (Rgba32(0uy, 0uy, 255uy, 255uy)) "blue pixel"

                                        let decoded = TextureImage.decodeUnchecked 2 1 path

                                        Expect.equal
                                            decoded.Rgba
                                            image.Rgba
                                            "both decoders produce the same RGBA bytes"

                                        let pixels = decoded.Pixels
                                        decoded.Rgba[7] <- 128uy
                                        Expect.equal pixels[1].A 128uy "the typed span aliases the decoded byte array"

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
                        Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
                            task {
                                let path = Path.Combine(root, "all-slots.pmx")
                                writeTwoPixelBmp (Path.Combine(root, "Toon01.BMP"))

                                writePmxFixture
                                    ([ 0..9 ] @ [ 0 ])
                                    None
                                    path
                                    (3 :: List.replicate 10 0)
                                    []
                                    [ "toon01.bmp" ]

                                let model = Model.load path
                                Expect.equal model.Textures.Length 11 "one local texture and one ramp per shared slot"

                                Expect.equal
                                    model.Materials[0].ToonTexture
                                    model.Materials[10].ToonTexture
                                    "reused slot"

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
                                        let pixels = ramp.Pixels.ToArray()

                                        Expect.isTrue
                                            (pixels |> Array.forall (fun pixel -> pixel.A = 255uy))
                                            "opaque ramp"

                                        Expect.isTrue
                                            (pixels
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
                                    ramps[slot].Pixels.ToArray()
                                    |> Array.filter (fun pixel -> pixel <> white && pixel <> shadows[slot])
                                    |> Array.length

                                Expect.isGreaterThan
                                    (transitionWidth 0)
                                    (transitionWidth 9)
                                    "soft to crisp transitions"

                                let decodedPixels =
                                    model.Textures |> Array.sumBy (fun ramp -> int64 ramp.PixelCount)

                                let budget = Model.textureBudget model
                                budget.Reserve(268435456L - decodedPixels)

                                Expect.throwsT<InvalidOperationException>
                                    (fun () -> budget.Reserve 1L)
                                    "ramps count in the budget"
                            })

                    testCaseTask "shared Toon ramps are reserved before local texture decoding"
                    <| fun () ->
                        Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
                            task {
                                // The PNG advertises 8192 by 8192 pixels and has no image data to decode.
                                let header =
                                    Convert.FromBase64String
                                        "iVBORw0KGgoAAAANSUhEUgAAIAAAACAACAIAAAD9yF0OAAAAAElFTkSuQmCC"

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
                                Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
                                    task {
                                        writeTransparentTga (Path.Combine(root, "transparent.tga"))
                                        let path = Path.Combine(root, "fixture.pmx")
                                        writePmx path [ 3 ] [] (Some "transparent.tga")
                                        let loaded = Model.load path

                                        Expect.equal
                                            loaded.Textures.Length
                                            2
                                            "different alpha roles need distinct storage"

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
                    testCaseTask "PMX corruption reports a typed error with its section and reason"
                    <| fun () ->
                        Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
                            task {
                                let path = Path.Combine(root, "fixture.pmx")

                                let expectFormat section reason =
                                    Expect.throwsC (fun () -> Model.load path |> ignore) (fun error ->
                                        match error with
                                        | :? InvalidDataException as format ->
                                            Expect.stringContains format.Message section "identifies the PMX section"
                                            Expect.stringContains format.Message reason "identifies the format error"
                                        | _ -> failtestf "Expected InvalidDataException, got %O" error)

                                Expect.throwsT<FileNotFoundException>
                                    (fun () -> Model.load path |> ignore)
                                    "missing files are I/O errors"

                                File.WriteAllText(path, "not a PMX")
                                expectFormat "header" "Expected a PMX model"
                                File.WriteAllText(path, "PMX ")
                                expectFormat "header" "Truncated"

                                writePmx path [ 3 ] [] None
                                let valid = File.ReadAllBytes path

                                // The fixture ends with a four-byte display frame count.
                                File.WriteAllBytes(path, valid[.. valid.Length - 2])
                                expectFormat "display frames" "Truncated"

                                let withRigidBodies = Array.append valid [| 1uy; 0uy; 0uy; 0uy |]
                                File.WriteAllBytes(path, withRigidBodies)
                                expectFormat "rigid bodies" "Truncated"

                                let withJoints = Array.append valid [| 0uy; 0uy; 0uy; 0uy; 1uy; 0uy; 0uy; 0uy |]
                                File.WriteAllBytes(path, withJoints)
                                expectFormat "joints" "Truncated"

                                writePmx path [ 1; 2 ] [] None
                                expectFormat "materials" "triangle range"

                                writePmx path [ 3 ] [] (Some "../outside.png")
                                expectFormat "texture" "escapes model directory"

                                writePmx path [ 3 ] [] (Some "broken.png")
                                expectFormat "texture" "Missing or ambiguous texture"
                                File.WriteAllText(Path.Combine(root, "broken.png"), "invalid image")
                                expectFormat "texture" "Unsupported or invalid texture image"
                            })
                    testCaseTask "PMX admission enforces picking capacity and complete material triangles before assets"
                    <| fun () ->
                        task {
                            do!
                                Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
                                    task {
                                        let path = Path.Combine(root, "fixture.pmx")
                                        writePmx path (3 :: List.replicate 254 0) [] None
                                        let loaded = Model.load path
                                        Expect.equal loaded.Materials.Length 255 "highest picking ID is supported"

                                        Expect.isTrue
                                            loaded.Materials[0].DoubleSided
                                            "authored sidedness survives import"

                                        for ranges, expected in
                                            [
                                                [], "1 to 255"
                                                3 :: List.replicate 255 0, "1 to 255"
                                                [ 1; 2 ], "triangle range"
                                                [ 3; 3 ], "triangle range"
                                            ] do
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
                                Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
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
                                Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
                                    task {
                                        let path = Path.Combine(root, "tui.json")

                                        let initial =
                                            { ClientPreferences.defaults with
                                                avatar = Some options
                                            }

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
                    testCaseTask "focus reports preserve PMX playback and tiny viewports suspend it"
                    <| fun () ->
                        withClient true false (fun device _ renderer _ _ ->
                            task {
                                do!
                                    Fixtures.eventually 5. "startup avatar frame" (fun () ->
                                        device.Contains "AAAAAAAA")

                                let first = renderer.Request.State
                                Expect.equal first.Presence AvatarPresence.Awake "startup presence"

                                for report in [ "\u001b[O"; "\u001b[I" ] do
                                    let before = renderer.Request.State.Time
                                    device.Push report

                                    do!
                                        Fixtures.eventually 5. "another animated frame after focus report" (fun () ->
                                            renderer.Request.Animating && renderer.Request.State.Time > before + 0.08)

                                    Expect.equal
                                        renderer.Request.State.Presence
                                        AvatarPresence.Awake
                                        "focus preserves presence"

                                    Expect.equal
                                        renderer.Request.State.PresenceStart
                                        first.PresenceStart
                                        "focus preserves the wake anchor"

                                device.Resize(20, 5)

                                do!
                                    Fixtures.eventually 5. "native tiny viewport" (fun () ->
                                        not (device.Contains "AAAAAAAA"))

                                let count = renderer.Count
                                do! Task.Delay 120
                                Expect.equal renderer.Count count "the tiny viewport suspends frame production"

                                device.Resize(20, 6)

                                do!
                                    Fixtures.eventually 5. "six rows resume rendering" (fun () ->
                                        renderer.Request.Rows = 6
                                        && renderer.Request.Columns = 20
                                        && renderer.Request.Animating)
                            })
                    testCaseTask "real conversation receives streaming text alongside avatar and survives resize"
                    <| fun () ->
                        task {
                            do!
                                withClient true false (fun device peer renderer created token ->
                                    task {
                                        return!
                                            task {
                                                do!
                                                    Fixtures.eventually 5. "avatar frame" (fun () ->
                                                        device.Contains "AAAAAAAA")

                                                Expect.equal (created ()) 1 "one worker per client"

                                                Expect.equal
                                                    renderer.Request.State.Presence
                                                    AvatarPresence.Awake
                                                    "idle client starts awake"

                                                do!
                                                    peer.Notify(
                                                        ServerFrame.Event(
                                                            HostEvent.Delta(
                                                                "main",
                                                                Some "call-avatar",
                                                                false,
                                                                "Actual backend stream"
                                                            )
                                                        ),
                                                        token
                                                    )


                                                do!
                                                    Fixtures.eventually 5. "backend stream" (fun () ->
                                                        device.Contains "Actual backend stream")

                                                do!
                                                    Fixtures.eventually 5. "stream animation" (fun () ->
                                                        renderer.Speaking)

                                                Expect.equal
                                                    renderer.Request.State.Presence
                                                    AvatarPresence.Awake
                                                    "backend choreography keeps the avatar awake"

                                                Expect.equal
                                                    renderer.Request.State.PresenceFrom
                                                    0.f
                                                    "the stream preserves the awake blend"

                                                device.Push "draft remains"

                                                do!
                                                    Fixtures.eventually 5. "draft" (fun () ->
                                                        device.Contains "draft remains")

                                                device.Resize(80, 21)

                                                do!
                                                    Fixtures.eventually 5. "smaller full backdrop" (fun () ->
                                                        renderer.Request.Columns = 80
                                                        && renderer.Request.Rows = 21
                                                        && device.Contains "AAAAAAAA"
                                                        && device.Contains "draft remains")

                                                device.Resize(100, 45)

                                                return!
                                                    Fixtures.eventually 5. "restored avatar" (fun () ->
                                                        device.Contains "AAAAAAAA" && device.Contains "draft remains")

                                            }
                                    })

                        }
                    testCaseTask "multiline and wrapped drafts retain editor space over the avatar"
                    <| fun () ->
                        task {
                            let mutable presentation: TestPresentation option = None

                            do!
                                withClientAttached
                                    (fun value -> presentation <- Some value)
                                    ClientPreferences.defaults
                                    true
                                    false
                                    (fun device _ renderer _ _ ->
                                        task {
                                            let terminal = presentation.Value

                                            do!
                                                Fixtures.eventually 5. "avatar frame" (fun () ->
                                                    terminal.ScreenContains "AAAAAAAA")

                                            device.Resize(100, 29)

                                            do!
                                                Fixtures.eventually 5. "full backdrop with footer" (fun () ->
                                                    renderer.Request.Rows = 29
                                                    && (terminal.Bounds "footer.supporting"
                                                        |> Option.exists (fun b -> b.Y = 28)))

                                            let editorHeight (frame: TestFrame) =
                                                frame.Bounds ComposerControl.Editor.key |> Option.map _.Height

                                            let shown check = terminal.Frame |> Option.exists check

                                            let lines = [ for i in 1..6 -> sprintf "draft-line-%d" i ]

                                            let paste text =
                                                device.Push("\u001b[200~" + text + "\u001b[201~")

                                            paste (String.concat "\n" lines)

                                            do!
                                                Fixtures.eventually 5. "six visible input rows" (fun () ->
                                                    shown (fun frame ->
                                                        editorHeight frame = Some 6
                                                        && frame.Size = struct (100, 29)
                                                        && List.forall frame.ScreenContains lines)
                                                    && renderer.Request.Rows = 29)

                                            device.Resize(80, 27)

                                            do!
                                                Fixtures.eventually 5. "small window keeps six input rows" (fun () ->
                                                    shown (fun frame ->
                                                        frame.ScreenContains "AAAAAAAA"
                                                        && frame.Size = struct (80, 27)
                                                        && editorHeight frame = Some 6
                                                        && List.forall frame.ScreenContains lines)
                                                    && renderer.Request.Rows = 27)

                                            let tallRows = 45
                                            device.Resize(100, tallRows)

                                            do!
                                                Fixtures.eventually 5. "avatar and draft restored" (fun () ->
                                                    shown (fun frame ->
                                                        frame.Size = struct (100, tallRows)
                                                        && frame.ScreenContains "AAAAAAAA"
                                                        && List.forall frame.ScreenContains lines))

                                            device.Push "\u0003"

                                            do!
                                                Fixtures.eventually 5. "draft cleared" (fun () ->
                                                    terminal.Frame |> Option.bind editorHeight = Some 1
                                                    && renderer.Request.Rows = tallRows
                                                    && not (terminal.ScreenContains "draft-line-1"))

                                            paste (String.replicate 500 "x")

                                            do!
                                                Fixtures.eventually 5. "automatic wrapping uses six rows" (fun () ->
                                                    terminal.Frame |> Option.bind editorHeight = Some 6)

                                            device.Push "\u0003"

                                            return!
                                                Fixtures.eventually
                                                    5.
                                                    "backdrop dimensions are independent of draft height"
                                                    (fun () ->
                                                        terminal.Frame |> Option.bind editorHeight = Some 1
                                                        && renderer.Request.Rows = tallRows)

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
                                                        Fixtures.eventually 5. "avatar failure" (fun () ->
                                                            device.Contains "Avatar disabled: synthetic GPU failure")

                                                with error ->
                                                    failtestf "%s. Screen: %s" error.Message device.Text

                                                do!
                                                    Fixtures.eventually
                                                        5.
                                                        "failed renderer disposed during the session"
                                                        (fun () -> renderer.Disposed)

                                                do!
                                                    peer.Notify(
                                                        ServerFrame.Event(
                                                            HostEvent.Delta(
                                                                "main",
                                                                Some "call-after-failure",
                                                                false,
                                                                "Backend still works"
                                                            )
                                                        ),
                                                        token
                                                    )


                                                do!
                                                    Fixtures.eventually 5. "backend after GPU failure" (fun () ->
                                                        device.Contains "Backend still works")

                                                device.Push "usable draft"

                                                return!
                                                    Fixtures.eventually 5. "composer after GPU failure" (fun () ->
                                                        device.Contains "usable draft")

                                            }
                                    })

                        }
                    testCaseTask "pointer reaches the empty landing backdrop and hidden controls preserve the draft"
                    <| fun () ->
                        let mutable presentation: TestPresentation option = None

                        withClientAttached
                            (fun terminal -> presentation <- Some terminal)
                            ClientPreferences.defaults
                            true
                            false
                            (fun device _ renderer _ token ->
                                task {
                                    let terminal = presentation.Value
                                    do! terminal.WaitFor("AAAAAAAA", token)

                                    Expect.equal
                                        (renderer.Request.Columns, renderer.Request.Rows)
                                        (100, 45)
                                        "the renderer fills the terminal"

                                    device.Push "\u001b[<0;21;12M\u001b[<32;26;15M\u001b[<0;26;15m"

                                    do!
                                        Fixtures.eventually 5. "landing pointer drag orbits and wakes" (fun () ->
                                            renderer.Request.State.Yaw <> 0.f
                                            && renderer.Request.State.Presence = AvatarPresence.Awake)

                                    device.Push "\u001b[<64;21;12M"

                                    do!
                                        Fixtures.eventually 5. "landing wheel zooms" (fun () ->
                                            renderer.Request.State.Zoom > 1.f)

                                    device.Push "retained draft\u001bv"

                                    do!
                                        terminal.WaitForFrame(
                                            "hidden overlay without the draft",
                                            (fun frame ->
                                                if
                                                    frame.ScreenContains "Esc show UI"
                                                    && not (frame.ScreenContains "retained draft")
                                                then
                                                    Some()
                                                else
                                                    None),
                                            token,
                                            timeout = TimeSpan.FromSeconds 3.
                                        )

                                    device.Push "\u001b[<0;21;4M\u001b[<0;21;4m"

                                    do!
                                        Fixtures.eventually 5. "face click nods" (fun () ->
                                            renderer.Request.State.Action = Galatea.Avatar.Action.Nod)

                                    Expect.equal
                                        renderer.Request.State.Expression
                                        Expression.Neutral
                                        "the click preserves idle expression"

                                    do!
                                        Fixtures.eventually
                                            5.
                                            "face click settles without more terminal input"
                                            (fun () ->
                                                let state = renderer.Request.State
                                                state.Action = Action.Idle && state.Gaze = Vector2(0.f, -0.22f))

                                    device.Push "\u001b[<0;25;30M\u001b[<0;25;30m"

                                    do!
                                        Fixtures.eventually 5. "body click waves" (fun () ->
                                            renderer.Request.State.Action = Galatea.Avatar.Action.Wave)

                                    device.Push "\t"

                                    do!
                                        Fixtures.eventually 5. "framing" (fun () ->
                                            renderer.Request.State.Composition = Composition.Close)

                                    device.Push "\u001b[1;2C"
                                    do! Fixtures.eventually 5. "key pan" (fun () -> renderer.Request.State.Pan.X > 0.f)

                                    device.Push "\u001b[<0;21;4M\u001b[<0;21;4m\u001b[<0;21;4M\u001b[<0;21;4m"

                                    do!
                                        Fixtures.eventually 5. "double click resets camera" (fun () ->
                                            renderer.Request.State.Composition = Composition.UpperBody
                                            && renderer.Request.State.Pan = Vector3.Zero)

                                    device.Push "\u001b"

                                    do!
                                        Fixtures.eventually 5. "Escape restores the untouched draft" (fun () ->
                                            device.Contains "retained draft")

                                    device.Push "\u0010Diagnostics\r"

                                    do!
                                        Fixtures.eventually 5. "diagnostic renderer label" (fun () ->
                                            device.Contains "Synthetic GPU")

                                    device.Push "\u0010Diagnostics\r"

                                    do!
                                        Fixtures.eventually 5. "diagnostics closed" (fun () ->
                                            not (device.Contains "Synthetic GPU"))

                                    device.Push " appended"

                                    do!
                                        Fixtures.eventually 5. "composer retains its content" (fun () ->
                                            device.Contains "retained draft appended")
                                })

                    testCaseTask "Config overlays the full backdrop and Escape restores a hidden drawer"
                    <| fun () ->
                        withClient true false (fun device _ renderer _ _ ->
                            task {
                                do! Fixtures.eventually 5. "avatar frame" (fun () -> device.Contains "AAAAAAAA")
                                device.Push "\u0010settings\r"

                                do!
                                    Fixtures.eventually 5. "Config with live backdrop" (fun () ->
                                        device.Contains "◇ Config" && device.Contains "AAAAAAAA")

                                device.Resize(136, 38)

                                do!
                                    Fixtures.eventually 5. "full resize with Config" (fun () ->
                                        renderer.Request.Columns = 136
                                        && renderer.Request.Rows = 38
                                        && device.Contains "◇ Config")

                                device.Push "\u001bv"

                                do!
                                    Fixtures.eventually 5. "Config hidden" (fun () ->
                                        device.Contains "Esc show UI" && not (device.Contains "◇ Config"))

                                device.Push "\u001b"
                                do! Fixtures.eventually 5. "Config restored" (fun () -> device.Contains "◇ Config")
                                device.Push "\u001b"

                                do!
                                    Fixtures.eventually 5. "Config closed" (fun () ->
                                        device.Contains "❯ " && not (device.Contains "◇ Config"))
                            })
                    testCaseTask "Display opens Config and switches Chars, Pixel, Braille, and Kitty live"
                    <| fun () ->
                        task {
                            do!
                                withClientPreferences
                                    ClientPreferences.defaults
                                    true
                                    false
                                    (fun device _ renderer _ _ ->
                                        task {
                                            device.Resize(136, 38)

                                            do!
                                                Fixtures.eventually 5. "initial Full mode frame" (fun () ->
                                                    renderer.Count > 0
                                                    && renderer.Request.State.Mode =
                                                        (AvatarRenderMode.Cell CellDisplay.Chars)
                                                    && device.Contains "AAAAAAAA")

                                            device.Push "\u0010Display\r"

                                            do!
                                                Fixtures.eventually 5. "Display settings focused" (fun () ->
                                                    device.Contains "Avatar display")

                                            device.Push "\r"

                                            do!
                                                Fixtures.eventually 5. "Display choices" (fun () ->
                                                    device.Contains "◇ Config · Avatar display")

                                            device.Push "\u001b[B\r"

                                            do!
                                                Fixtures.eventually 5. "live Pixel mode frame" (fun () ->
                                                    renderer.Request.State.Mode =
                                                        AvatarRenderMode.Cell CellDisplay.Pixel)

                                            device.Push "\u001b[C"

                                            do!
                                                Fixtures.eventually 5. "live Braille mode frame" (fun () ->
                                                    renderer.Request.State.Mode =
                                                        (AvatarRenderMode.Cell CellDisplay.Braille)
                                                    && device.Contains "⣿⣿⣿⣿")

                                            device.Push "\u001b[C"

                                            do!
                                                Fixtures.eventually 5. "live Kitty Graphics placement" (fun () ->
                                                    renderer.Request.State.Mode = AvatarRenderMode.Graphics
                                                    && device.Output.Contains(
                                                        "\u001b_Ga=T,f=100,i=42,p=1,c=136,r=38,z=-1",
                                                        StringComparison.Ordinal
                                                    ))

                                            device.Push "\u001b[D"

                                            do!
                                                Fixtures.eventually 5. "Kitty returns to Braille" (fun () ->
                                                    renderer.Request.State.Mode =
                                                        (AvatarRenderMode.Cell CellDisplay.Braille))

                                            device.Push "\u001b[D"

                                            do!
                                                Fixtures.eventually 5. "Braille returns to Pixel" (fun () ->
                                                    renderer.Request.State.Mode =
                                                        AvatarRenderMode.Cell CellDisplay.Pixel)

                                            device.Push "\u001b[D"

                                            return!
                                                Fixtures.eventually
                                                    5.
                                                    "live return to Chars deletes Kitty placement"
                                                    (fun () ->
                                                        renderer.Request.State.Mode =
                                                            (AvatarRenderMode.Cell CellDisplay.Chars)
                                                        && device.Contains "AAAAAAAA"
                                                        && device.Output.Contains(
                                                            "\u001b_Ga=d,d=i,i=42,q=2\u001b\\",
                                                            StringComparison.Ordinal
                                                        ))
                                        })
                        }
                    testCaseTask "remote and multiplexed PMX Auto draws chars and shows the detected link in Config"
                    <| fun () ->
                        task {
                            let preferences =
                                { ClientPreferences.defaults with
                                    avatar =
                                        Some
                                            { options with
                                                Display = AvatarDisplay.Auto
                                            }
                                }

                            for environment, link in
                                [
                                    [ "SSH_CONNECTION", "client 1 server 22" ], "over SSH/Mosh"
                                    [ "SSH_TTY", "/dev/pts/1"; "TMUX", "fixture" ], "in tmux/screen"
                                    [ "TERM", "xterm-256color"; "STY", "1234.session" ], "in tmux/screen"
                                ] do
                                do!
                                    withClientTerminalFull
                                        environment
                                        (Some true)
                                        (Some true)
                                        None
                                        ignore
                                        preferences
                                        true
                                        false
                                        (fun device _ renderer _ _ ->
                                            task {
                                                do!
                                                    Fixtures.eventually 5. "remote character frame" (fun () ->
                                                        renderer.Count > 0
                                                        && renderer.Request.State.Mode =
                                                            (AvatarRenderMode.Cell CellDisplay.Chars)
                                                        && device.Contains "AAAAAAAA")

                                                device.Push "\u0010Display\r"

                                                do!
                                                    Fixtures.eventually 5. "remote display footer" (fun () ->
                                                        device.Contains
                                                            $"Auto uses chars %s{link}. Images may lag or fail to appear.")

                                                device.Push "\u001b[C"

                                                do!
                                                    Fixtures.eventually 5. "Chars restores the menu hint" (fun () ->
                                                        device.Contains "←→ step · Enter choose · / filter")
                                            })
                        }

                    testCaseTask "full-screen Kitty remains behind the omni-palette and outside clicks close it"
                    <| fun () ->
                        task {
                            let autoPrefs =
                                { ClientPreferences.defaults with
                                    avatar =
                                        Some
                                            { options with
                                                Display = AvatarDisplay.Auto
                                            }
                                }

                            // 1. In a plain/multiplexed terminal with neither Kitty nor Sixel replies, Auto falls back cleanly to Full cells.
                            do!
                                withClientPreferences autoPrefs true false (fun device _ renderer _ _ ->
                                    task {
                                        device.Resize(136, 38)

                                        return!
                                            Fixtures.eventually
                                                5.
                                                "non-graphics terminal falls back to Full cells without blank stage"
                                                (fun () ->
                                                    renderer.Count > 0
                                                    && renderer.Request.State.Mode =
                                                        (AvatarRenderMode.Cell CellDisplay.Chars)
                                                    && device.Contains "AAAAAAAA"
                                                    && not (
                                                        device.Output.Contains(
                                                            "\u001b_Ga=T",
                                                            StringComparison.Ordinal
                                                        )
                                                    ))
                                    })

                            // 2. When terminal answers Kitty a=q probe, Auto activates Kitty PNG and root modal scrim blocks/closes on stage click.
                            let mutable presentation: TestPresentation option = None

                            do!
                                withClientTerminalFull
                                    []
                                    (Some true)
                                    None
                                    None
                                    (fun terminal -> presentation <- Some terminal)
                                    autoPrefs
                                    true
                                    false
                                    (fun device _ renderer _ _ ->
                                        task {
                                            let terminal = presentation.Value
                                            device.Resize(136, 38)

                                            do!
                                                Fixtures.eventually 5. "full-screen Kitty placement" (fun () ->
                                                    renderer.Count > 0
                                                    && renderer.Request.Columns = 136
                                                    && renderer.Request.Rows = 38
                                                    && device.Output.Contains(
                                                        "\u001b_Ga=T,f=100,i=42,p=1,c=136,r=38,z=-1",
                                                        StringComparison.Ordinal
                                                    ))

                                            let shaded = renderer.Request.Scrims
                                            let outputStart = device.Output.Length
                                            device.Push "\u0010"

                                            do!
                                                Fixtures.eventually
                                                    5.
                                                    "omni-palette overlays the existing image"
                                                    (fun () ->
                                                        terminal.ScreenContains "Enter run · Esc close"
                                                        && renderer.Request.Scrims <> shaded)

                                            Expect.isFalse
                                                (device.Output
                                                    .Substring(outputStart)
                                                    .Contains("\u001b_Ga=d,d=i,i=42", StringComparison.Ordinal))
                                                "a frosted modal keeps Kitty attached"

                                            device.Push "\u001b[<0;1;2M\u001b[<0;1;2m"

                                            do!
                                                Fixtures.eventually 5. "outside click closes omni-palette" (fun () ->
                                                    not (terminal.ScreenContains "Enter run · Esc close"))
                                        })
                        }
                    testCaseTask
                        "Sixel terminal auto-selects 10x20 cell pixels and the hidden stage cycles Chars, Pixel, Braille, and Sixel"
                    <| fun () ->
                        task {
                            let autoPrefs =
                                { ClientPreferences.defaults with
                                    avatar =
                                        Some
                                            { options with
                                                Display = AvatarDisplay.Auto
                                            }
                                }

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
                                                Fixtures.eventually
                                                    5.
                                                    "auto Sixel 1360x760 placement on Sixel terminal"
                                                    (fun () ->
                                                        renderer.Count > 0
                                                        && renderer.Request.State.Mode = AvatarRenderMode.Sixel
                                                        && renderer.Request.CellPixelWidth = 10
                                                        && renderer.Request.CellPixelHeight = 20
                                                        && device.Output.Contains(
                                                            "\u001bP0;1;0q\"1;1;1360;760#",
                                                            StringComparison.Ordinal
                                                        )
                                                        && not (
                                                            device.Output.Contains(
                                                                "\u001b_Ga=T",
                                                                StringComparison.Ordinal
                                                            )
                                                        ))

                                            device.Push "\u001bv"

                                            do!
                                                Fixtures.eventually 5. "camera stage has focus" (fun () ->
                                                    device.Contains "Esc show UI")

                                            device.Push "m"

                                            do!
                                                Fixtures.eventually 5. "Sixel to Full repaints stage cells" (fun () ->
                                                    renderer.Request.State.Mode =
                                                        (AvatarRenderMode.Cell CellDisplay.Chars)
                                                    && device.Contains "AAAAAAAA"
                                                    && not (
                                                        device.Output.Contains(
                                                            "\u001b_Ga=T",
                                                            StringComparison.Ordinal
                                                        )
                                                    ))

                                            device.Push "m"

                                            do!
                                                Fixtures.eventually 5. "Chars to Pixel" (fun () ->
                                                    renderer.Request.State.Mode =
                                                        AvatarRenderMode.Cell CellDisplay.Pixel)

                                            device.Push "m"

                                            do!
                                                Fixtures.eventually 5. "Pixel to Braille" (fun () ->
                                                    renderer.Request.State.Mode =
                                                        (AvatarRenderMode.Cell CellDisplay.Braille)
                                                    && device.Contains "⣿⣿⣿⣿")

                                            device.Push "m"

                                            return!
                                                Fixtures.eventually 5. "Braille back to Sixel" (fun () ->
                                                    renderer.Request.State.Mode = AvatarRenderMode.Sixel)
                                        })
                        }
                    for label, environment, kitty, sixel, initial, first, cycle in
                        [
                            "Kitty",
                            [],
                            true,
                            false,
                            AvatarDisplay.Auto,
                            AvatarRenderMode.Graphics,
                            [
                                (AvatarDisplay.Cell CellDisplay.Chars), (AvatarRenderMode.Cell CellDisplay.Chars)
                                (AvatarDisplay.Cell CellDisplay.Pixel), (AvatarRenderMode.Cell CellDisplay.Pixel)
                                (AvatarDisplay.Cell CellDisplay.Braille), (AvatarRenderMode.Cell CellDisplay.Braille)
                                AvatarDisplay.Kitty, AvatarRenderMode.Graphics
                            ]
                            "Sixel-only",
                            [],
                            false,
                            true,
                            AvatarDisplay.Auto,
                            AvatarRenderMode.Sixel,
                            [
                                (AvatarDisplay.Cell CellDisplay.Chars), (AvatarRenderMode.Cell CellDisplay.Chars)
                                (AvatarDisplay.Cell CellDisplay.Pixel), (AvatarRenderMode.Cell CellDisplay.Pixel)
                                (AvatarDisplay.Cell CellDisplay.Braille), (AvatarRenderMode.Cell CellDisplay.Braille)
                                AvatarDisplay.Sixel, AvatarRenderMode.Sixel
                            ]
                            "forced Sixel",
                            [],
                            true,
                            true,
                            AvatarDisplay.Sixel,
                            AvatarRenderMode.Sixel,
                            [
                                (AvatarDisplay.Cell CellDisplay.Chars), (AvatarRenderMode.Cell CellDisplay.Chars)
                                (AvatarDisplay.Cell CellDisplay.Pixel), (AvatarRenderMode.Cell CellDisplay.Pixel)
                                (AvatarDisplay.Cell CellDisplay.Braille), (AvatarRenderMode.Cell CellDisplay.Braille)
                                AvatarDisplay.Sixel, AvatarRenderMode.Sixel
                            ]
                            "remote Auto",
                            [ "SSH_CONNECTION", "client 1 server 22" ],
                            true,
                            true,
                            AvatarDisplay.Auto,
                            (AvatarRenderMode.Cell CellDisplay.Chars),
                            [
                                (AvatarDisplay.Cell CellDisplay.Pixel), (AvatarRenderMode.Cell CellDisplay.Pixel)
                                (AvatarDisplay.Cell CellDisplay.Braille), (AvatarRenderMode.Cell CellDisplay.Braille)
                                (AvatarDisplay.Cell CellDisplay.Chars), (AvatarRenderMode.Cell CellDisplay.Chars)
                            ]
                        ] do
                        testCaseTask $"hidden PMX shortcuts persist and restore %s{label} with one renderer"
                        <| fun () ->
                            Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
                                let path = Path.Combine(root, "tui.json")
                                let current = { options with Display = initial }

                                let defaults =
                                    { ClientPreferences.defaults with
                                        avatar = Some current
                                    }

                                ClientPresentationFixture.savePreferences path defaults
                                |> Result.defaultWith failtest

                                let savedAvatar () =
                                    (ClientPreferences.load path |> Result.defaultWith failtest).avatar.Value

                                let saved () = (savedAvatar ()).Display

                                let run check =
                                    runClientTerminal
                                        root
                                        path
                                        environment
                                        (Some kitty)
                                        (Some sixel)
                                        None
                                        ignore
                                        true
                                        false
                                        check

                                task {
                                    do!
                                        run (fun device _ renderer created _ ->
                                            task {
                                                do!
                                                    Fixtures.eventually 5. "initial PMX renderer mode" (fun () ->
                                                        renderer.Count > 0 && renderer.Request.State.Mode = first)

                                                device.Push "\u001bv"

                                                do!
                                                    Fixtures.eventually 5. "hidden PMX" (fun () ->
                                                        device.Contains "m display")

                                                Expect.isTrue
                                                    (device.Contains "c color")
                                                    "PMX offers the shared color shortcut"

                                                for display, mode in cycle do
                                                    device.Push "m"

                                                    do!
                                                        Fixtures.eventually
                                                            5.
                                                            $"persisted {display} is live"
                                                            (fun () ->
                                                                renderer.Request.State.Mode = mode
                                                                && saved () = display)

                                                    Expect.isTrue
                                                        (device.Contains "Esc show UI")
                                                        "shortcut keeps overlay hidden"

                                                    if
                                                        label = "forced Sixel"
                                                        && display = (AvatarDisplay.Cell CellDisplay.Chars)
                                                    then
                                                        let before = renderer.Request.State
                                                        device.SetColors((240uy, 240uy, 240uy), (20uy, 20uy, 20uy))
                                                        let start = device.Output.Length
                                                        device.Push "\u001b[?997;2n"

                                                        do!
                                                            Fixtures.eventually
                                                                5.
                                                                "terminal palette reaches the renderer"
                                                                (fun () ->
                                                                    device.Output.Substring(start).Contains
                                                                        "\u001b]11;?"
                                                                    && renderer.Request.State.BackdropColor
                                                                       <> before.BackdropColor
                                                                    && renderer.Request.State.ForegroundColor =
                                                                        0x141414u)

                                                        Expect.isTrue
                                                            renderer.Request.Animating
                                                            "palette preserves playback"

                                                Expect.equal (created ()) 1 "cycling keeps the same renderer"
                                                let beforeColor = renderer.Request.State

                                                device.Push "\u001b[99;2u"

                                                do!
                                                    Fixtures.eventually
                                                        5.
                                                        "c persists Mono on the hidden stage"
                                                        (fun () ->
                                                            renderer.Request.State.Color = StageColor.Mono
                                                            && (savedAvatar ()).Color = StageColor.Mono
                                                            && device.Contains "Esc show UI")

                                                Expect.isTrue renderer.Request.Animating "color preserves playback"

                                                Expect.equal
                                                    renderer.Request.State.Yaw
                                                    beforeColor.Yaw
                                                    "color preserves camera"

                                                Expect.equal (created ()) 1 "color preserves the renderer"

                                                device.Push "\u001b"

                                                do!
                                                    Fixtures.eventually 5. "show UI after color save" (fun () ->
                                                        not (device.Contains "Esc show UI"))

                                                device.Push "\u0010Display\r"
                                                let display, _ = List.last cycle

                                                do!
                                                    Fixtures.eventually
                                                        5.
                                                        "Config shows saved shortcut choice"
                                                        (fun () ->
                                                            device.Contains "Avatar display"
                                                            && device.Contains
                                                                $"‹ %s{AvatarOptions.displayKey display} ›")
                                            })

                                    do!
                                        run (fun device _ renderer created _ ->
                                            task {
                                                let display, mode = List.last cycle

                                                do!
                                                    Fixtures.eventually
                                                        5.
                                                        "restart honors explicit saved mode"
                                                        (fun () ->
                                                            renderer.Count > 0
                                                            && renderer.Request.State.Mode = mode
                                                            && renderer.Request.State.Color = StageColor.Mono)

                                                device.Push "\u0010Display\r"

                                                do!
                                                    Fixtures.eventually
                                                        5.
                                                        "restart Config shows saved choice"
                                                        (fun () ->
                                                            device.Contains "Avatar display"
                                                            && device.Contains
                                                                $"‹ %s{AvatarOptions.displayKey display} ›")

                                                let steps =
                                                    if display = AvatarDisplay.Sixel then
                                                        [ "auto", "\u001b[C" ]
                                                    elif display = AvatarDisplay.Kitty then
                                                        [
                                                            "braille", "\u001b[D"
                                                            "pixel", "\u001b[D"
                                                            "chars", "\u001b[D"
                                                            "auto", "\u001b[D"
                                                        ]
                                                    else
                                                        [ "auto", "\u001b[D" ]

                                                for key, press in steps do
                                                    device.Push press

                                                    do!
                                                        Fixtures.eventually 5. $"Config saved %s{key}" (fun () ->
                                                            device.Contains $"‹ %s{key} ›"
                                                            && AvatarOptions.displayKey (saved ()) = key)

                                                let autoMode =
                                                    if label = "forced Sixel" then
                                                        AvatarRenderMode.Graphics
                                                    else
                                                        first

                                                do!
                                                    Fixtures.eventually
                                                        5.
                                                        "Auto applies current terminal capabilities"
                                                        (fun () -> renderer.Request.State.Mode = autoMode)

                                                Expect.equal (created ()) 1 "returning to Auto preserves the renderer"
                                            })
                                })

                    testCaseTask "hidden PMX input stays on the stage until Alt+V restores the draft"
                    <| fun () ->
                        withClient true false (fun device _ renderer _ _ ->
                            task {
                                do! Fixtures.eventually 5. "normal overlay" (fun () -> device.Contains "❯ ")
                                device.Push "retained draft\u001bv"
                                do! Fixtures.eventually 5. "hidden stage" (fun () -> device.Contains "[Esc show UI]")

                                device.Push "text \r\u0010\u001bp\u001b[200~mcMC\u001b[201~m"

                                do!
                                    Fixtures.eventually 5. "mode shortcut keeps the overlay hidden" (fun () ->
                                        renderer.Request.State.Mode = AvatarRenderMode.Cell CellDisplay.Pixel
                                        && device.Contains "[Esc show UI]")

                                Expect.equal
                                    renderer.Request.State.Color
                                    StageColor.Color
                                    "bracketed paste did not toggle color"

                                device.Push "\u001bv"

                                do!
                                    Fixtures.eventually 5. "Alt+V restores the original draft" (fun () ->
                                        device.Contains "retained draft")

                                Expect.isFalse
                                    (device.Contains "retained drafttext")
                                    "typing and pasting were consumed"
                            })
                    testCaseTask "frame metrics count written avatar frames and omit hidden or repeated frames"
                    <| fun () ->
                        task {
                            do!
                                Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
                                    task {
                                        let path = Path.Combine(root, "metrics.json")
                                        use cells = new CellFrame(1, 1)
                                        let now = Stopwatch.GetTimestamp()

                                        let frame =
                                            {
                                                Request =
                                                    {
                                                        State = Scene.initial
                                                        Columns = 1
                                                        Rows = 1
                                                        CellPixelWidth = 8
                                                        CellPixelHeight = 16
                                                        Scrims = []
                                                        Animating = true
                                                        MotionActive = false
                                                        InputChangedAt = now
                                                    }
                                                Viewport = RenderedViewport.Frame cells
                                                RenderMilliseconds = 2.
                                                Sequence = 1L
                                                CapturedAt = now
                                                CompletedAt = now
                                                CaptureMilliseconds = 0.1
                                            }

                                        let timing =
                                            {
                                                StartedAt = now
                                                ComposedAt = now
                                                WrittenAt = now
                                                OutputCharacters = 10
                                            }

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
                                                    WrittenAt = now + Stopwatch.Frequency / 10L
                                                }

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
                                Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
                                    task {
                                        let device = TestTerminalDevice(100, 45)
                                        use peer = new ClientConnectionFixture()
                                        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                                        let mutable prepared = false

                                        let frameCommitted _ =
                                            prepared <- true
                                            cancellation.Cancel()

                                        do!
                                            (TestTerminalClient.runWithAvatar
                                                (fun _ _ -> failtest "disabled avatar must not initialize")
                                                device
                                                (ignore, frameCommitted)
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
                                Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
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
                                            TestJson.text (
                                                TestJson.objectValue
                                                    [
                                                        "model", box (loaded.Name)
                                                        "modelSha256", box (digest)
                                                        "lighting",
                                                        box (
                                                            (TestJson.objectValue
                                                                [
                                                                    "direction", box ([| -0.3f; 0.5f; -0.8f |])
                                                                    "key", box (1.1f)
                                                                    "fill", box (0.3f)
                                                                    "rim", box (0.1f)
                                                                    "shadow", box (0.6f)
                                                                    "exposure", box (1.f)
                                                                    "ao", box (0.4f)
                                                                    "bloom", box (0.25f)
                                                                    "hairShadow", box (0.35f)
                                                                ])
                                                        )
                                                        "materials",
                                                        box (
                                                            [|
                                                                (TestJson.objectValue
                                                                    [
                                                                        "index", box (0)
                                                                        "name", box ("material")
                                                                        "role", box ("face")
                                                                        "normalMap", box ("map.bmp")
                                                                        "normalStrength", box (0.8f)
                                                                        "sdfMap", box ("map.bmp")
                                                                        "normalSmooth", box (0.6f)
                                                                        "selfShadow", box (0.2f)
                                                                        "subsurface", box (0.35f)
                                                                        "subsurfaceColor",
                                                                        box ([| 0.95f; 0.32f; 0.26f |])
                                                                        "sheen", box (0.15f)
                                                                        "sheenColor", box ([| 0.9f; 0.95f; 1.0f |])
                                                                        "hairSpecular", box (0.7f)
                                                                        "hairShift", box (0.15f)
                                                                        "irisDepth", box (0.12f)
                                                                        "outlineTint", box (0.5f)
                                                                    ])
                                                            |]
                                                        )
                                                    ]
                                            )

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

                                    })
                        }
                    testCaseTask
                        "topological studio optics infer roles without name heuristics and VMD plus cross-joints evaluate cleanly"
                    <| fun () ->
                        task {
                            do!
                                Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
                                    task {
                                        // 1. Topological Studio inference on unnamed materials ("m0".."m5") of a humanoid rig.
                                        let bones =
                                            [|
                                                bone "下半身" (Vector3(0.f, 8.f, 0.f)) -1
                                                bone "上半身" (Vector3(0.f, 10.f, 0.f)) 0
                                                bone "頭" (Vector3(0.f, 13.5f, 0.f)) 1
                                                bone "左目" (Vector3(0.32f, 14.2f, -0.55f)) 2
                                                bone "右目" (Vector3(-0.32f, 14.2f, -0.55f)) 2
                                                bone "前髪" (Vector3(0.f, 14.9f, -0.45f)) 2
                                            |]

                                        let hairRb: RigidBody =
                                            {
                                                Name = "hair"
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
                                                Mode = 1uy
                                            }

                                        let mkQuad
                                            boneIdx
                                            (yLo: float32)
                                            (yHi: float32)
                                            (zLo: float32)
                                            (zHi: float32)
                                            =
                                            [|
                                                for x, y, z in
                                                    [
                                                        -0.35f, yLo, zLo
                                                        -0.35f, yHi, zHi
                                                        0.35f, yHi, zHi
                                                        0.35f, yLo, zLo
                                                    ] ->
                                                    {
                                                        Position = Vector3(x, y, z)
                                                        Normal = -Vector3.UnitZ
                                                        UV = Vector2(0.5f, 0.5f)
                                                        Bones = [| boneIdx |]
                                                        Weights = [| 1.f |]
                                                        Sdef = None
                                                        EdgeScale = 1.f
                                                    }
                                            |]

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
                                                [
                                                    eyeIndices
                                                    quadIdx 4
                                                    quadIdx 8
                                                    quadIdx 12
                                                    quadIdx 16
                                                    quadIdx 20
                                                ]

                                        let mkMat name (diffuse: Vector4) first count =
                                            {
                                                Name = name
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
                                                EdgeColor = Vector4(0.1f, 0.1f, 0.1f, 1.f)
                                            }

                                        let humanoid: Model =
                                            { model with
                                                Name = "humanoid-topo"
                                                SourceSha256 = Some(String.replicate 64 "F")
                                                Bones = bones
                                                Vertices = allVerts
                                                Indices = allIndices
                                                Materials =
                                                    [|
                                                        mkMat "m0" (Vector4(0.15f, 0.65f, 0.88f, 1.f)) 0 36
                                                        mkMat "m1" (Vector4(0.18f, 0.78f, 0.76f, 1.f)) 36 6
                                                        mkMat "m2" (Vector4(0.12f, 0.14f, 0.18f, 1.f)) 42 6
                                                        mkMat "m3" (Vector4(0.96f, 0.84f, 0.79f, 1.f)) 48 6
                                                        mkMat "m4" (Vector4(0.95f, 0.82f, 0.77f, 1.f)) 54 6
                                                        mkMat "m5" (Vector4(0.22f, 0.26f, 0.36f, 1.f)) 60 6
                                                    |]
                                                Morphs =
                                                    [|
                                                        Morph.vertex
                                                            "blink"
                                                            [|
                                                                struct (8, Vector3(0.f, -0.04f, 0.f))
                                                                struct (9, Vector3(0.f, -0.04f, 0.f))
                                                            |]
                                                    |]
                                                RigidBodies = [| hairRb |]
                                                Joints = [||]
                                                Height = 15.8f
                                            }

                                        let inferred = MaterialProfile.load humanoid None
                                        Expect.equal inferred.Materials.Length 6 "all humanoid materials classified"
                                        Expect.equal inferred.Materials[0].Role MaterialProfile.Role.Eye "eye inferred"

                                        Expect.isGreaterThan
                                            inferred.Materials[0].Anime[3]
                                            0.1f
                                            "iris parallax enabled"

                                        Expect.equal
                                            inferred.Materials[1].Role
                                            MaterialProfile.Role.Hair
                                            "hair inferred"

                                        Expect.isGreaterThan inferred.Materials[1].Anime[12] 0.5f "Kajiya-Kay enabled"

                                        Expect.isGreaterThan
                                            inferred.Materials[2].SeeThrough
                                            0.2f
                                            "brow seeThrough enabled"

                                        Expect.equal
                                            inferred.Materials[3].Role
                                            MaterialProfile.Role.Face
                                            "face inferred"

                                        Expect.isGreaterThan
                                            inferred.Materials[3].Anime[0]
                                            0.8f
                                            "face normalSmooth enabled"

                                        Expect.equal
                                            inferred.Materials[4].Role
                                            MaterialProfile.Role.Skin
                                            "body skin inferred"

                                        Expect.equal
                                            inferred.Materials[5].Role
                                            MaterialProfile.Role.Cloth
                                            "cloth inferred"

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
                                                Materials = [| mkMat "material" Vector4.One 0 3 |]
                                            }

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
                                            (fun () ->
                                                MaterialProfile.load singleModel (Some seeThroughPath) |> ignore)
                                            "out-of-range seeThrough rejected"

                                        // 2. Horizontal skirt cross-joint (横ジョイント) bounds lateral pleat separation.
                                        let skirtBones =
                                            [|
                                                bone "腰" (Vector3(0.f, 8.f, 0.f)) -1
                                                bone "裙L" (Vector3(-0.25f, 8.f, 0.f)) 0
                                                bone "裙R" (Vector3(0.25f, 8.f, 0.f)) 0
                                            |]

                                        let rbHip: RigidBody =
                                            { hairRb with
                                                Bone = 0
                                                Mode = 0uy
                                                Position = Vector3(0.f, 8.f, 0.f)
                                            }

                                        let rbL =
                                            { hairRb with
                                                Bone = 1
                                                Mode = 1uy
                                                Position = Vector3(-0.25f, 7.5f, 0.f)
                                            }

                                        let rbR =
                                            { hairRb with
                                                Bone = 2
                                                Mode = 1uy
                                                Position = Vector3(0.25f, 7.5f, 0.f)
                                            }

                                        let vertJoint targetRb : RigidJoint =
                                            {
                                                Name = "vert"
                                                BodyA = 0
                                                BodyB = targetRb
                                                Position = Vector3.Zero
                                                Rotation = Vector3.Zero
                                                RotationMin = Vector3(-0.7f, -0.7f, -0.7f)
                                                RotationMax = Vector3(0.7f, 0.7f, 0.7f)
                                                SpringRotation = Vector3(6.f, 6.f, 6.f)
                                            }

                                        let horizJoint: RigidJoint =
                                            {
                                                Name = "horiz"
                                                BodyA = 1
                                                BodyB = 2
                                                Position = Vector3.Zero
                                                Rotation = Vector3.Zero
                                                RotationMin = Vector3(-0.1f, -0.1f, -0.1f)
                                                RotationMax = Vector3(0.1f, 0.1f, 0.1f)
                                                SpringRotation = Vector3(20.f, 20.f, 20.f)
                                            }

                                        let skirtProfile: SecondaryMotion.Profile =
                                            {
                                                Springs =
                                                    [|
                                                        {
                                                            Bone = 1
                                                            Tip = Vector3(0.f, -1.f, 0.f)
                                                            Stiffness = 5.f
                                                            Damping = 4.f
                                                            Gravity = Vector3(-6.f, -2.f, 0.f)
                                                            Radius = 0.04f
                                                            MaxAngle = 0.9f
                                                        }
                                                        {
                                                            Bone = 2
                                                            Tip = Vector3(0.f, -1.f, 0.f)
                                                            Stiffness = 5.f
                                                            Damping = 4.f
                                                            Gravity = Vector3(6.f, -2.f, 0.f)
                                                            Radius = 0.04f
                                                            MaxAngle = 0.9f
                                                        }
                                                    |]
                                                Colliders = [||]
                                                ExplicitJson = false
                                            }

                                        let runSkirt joints =
                                            let m =
                                                { model with
                                                    Bones = skirtBones
                                                    RigidBodies = [| rbHip; rbL; rbR |]
                                                    Joints = joints
                                                    Height = 10.f
                                                }

                                            let eval = Animator.Evaluator(m, motion = skirtProfile)

                                            for step in 0..60 do
                                                eval.Evaluate
                                                    { Scene.initial with
                                                        Time = float step / 60.
                                                    }
                                                |> ignore

                                            let finalPose = eval.Evaluate { Scene.initial with Time = 1. }

                                            let tipL =
                                                Vector3.Transform(Vector3(-0.25f, 7.f, 0.f), finalPose.Matrices[1])

                                            let tipR =
                                                Vector3.Transform(Vector3(0.25f, 7.f, 0.f), finalPose.Matrices[2])

                                            Vector3.Distance(tipL, tipR)

                                        let uncoupledDist = runSkirt [| vertJoint 1; vertJoint 2 |]
                                        let coupledDist = runSkirt [| horizJoint; vertJoint 1; vertJoint 2 |]

                                        Expect.isLessThan
                                            coupledDist
                                            uncoupledDist
                                            "cross-joint restrains lateral tearing"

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
                                        let quarterBones = Array.copy pQuarter.Matrices

                                        let asleep =
                                            vmdEval.Evaluate
                                                { Scene.initial with
                                                    Time = 0.25
                                                    Presence = AvatarPresence.Sleeping
                                                    PresenceStart = -10.
                                                    PresenceFrom = 1.f
                                                }

                                        Expect.sequenceEqual
                                            asleep.Matrices
                                            quarterBones
                                            "the loaded VMD clip retains complete bone control"

                                        Expect.equal
                                            asleep.MorphWeights[0]
                                            blinkQuarter
                                            "the authored blink retains precedence"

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
                    for width in [ 36; 80 ] do
                        for scenario, folder, directory in
                            [
                                "loading model", false, None
                                "empty root", false, Some(Path.GetPathRoot(Path.GetTempPath()) |> nonNull)
                                "parent only", false, Some(Path.GetFullPath(Path.GetTempPath()))
                                "loading folder", true, None
                            ] do
                            testCaseTask $"Path picker arrow navigation at %d{width} columns with %s{scenario}"
                            <| fun () ->
                                task {
                                    let presentation = TestPresentation(width = width, height = 24)
                                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                                    let token = cancellation.Token
                                    let workdir = Path.GetFullPath(Path.GetTempPath())

                                    let model =
                                        AvatarSettingFields.defaultsForModel (Path.Combine(workdir, "model.pmx"))

                                    let act action =
                                        ClientTransition.update 0L (ClientEvent.Act action)

                                    let config, _ =
                                        act
                                            (ClientAction.OpenAvatarSettings AvatarSettingField.Model)
                                            { ClientState.create workdir "main" with
                                                preferences =
                                                    { ClientPreferences.defaults with
                                                        avatar = Some model
                                                    }
                                            }

                                    let field =
                                        if folder then
                                            FormField.Session SettingField.Workdir
                                        else
                                            FormField.Avatar AvatarSettingField.Model

                                    let loading, effects = act (ClientAction.BrowseSetting field) config

                                    let mutable state =
                                        match directory, effects with
                                        | None, [ ClientEffect.ReadPathPicker _ ] -> loading
                                        | Some path, [ ClientEffect.ReadPathPicker(id, _) ] ->
                                            let result =
                                                PathPickerReadResult.Directory(
                                                    {
                                                        directory = path
                                                        entries = []
                                                        truncated = false
                                                    },
                                                    None
                                                )

                                            ClientTransition.update
                                                0L
                                                (ClientEvent.PathPickerRead(id, Ok result))
                                                loading
                                            |> fst
                                        | _ -> failtestf "Expected a picker read, got %O" effects

                                    let saved =
                                        TaskCompletionSource<ClientPreferences>(
                                            TaskCreationOptions.RunContinuationsAsynchronously
                                        )

                                    let dispatch action =
                                        let next, effects = act action state
                                        state <- next

                                        for effect in effects do
                                            match effect with
                                            | ClientEffect.SavePreferences(_, preferences) ->
                                                saved.SetResult preferences
                                            | _ -> failtestf "Unexpected effect from arrow navigation: %O" effect

                                    let actions: ClientPresentationFixture.PanelActions =
                                        {
                                            dispatch = dispatch
                                            palette = TerminalTheme.createForBackground None
                                        }

                                    let ui =
                                        UiApp(
                                            presentation.Device,
                                            (fun () ->
                                                UiFrame.Plain(
                                                    ((fun () ->
                                                        ClientPresentationFixture.renderPanels actions state width 24)) ()
                                                )),
                                            interaction = (fun () -> state.interaction.terminal),
                                            onInteractionChange =
                                                (fun value -> state <- ClientTransition.commitTerminal value state),
                                            frameCommitted = presentation.CommitFrame
                                        )

                                    presentation.Attach ui
                                    let running = ui.RunAsync token
                                    let tree = PathPicker.listKey.terminalKey
                                    let filter = PanelKeys.entry PanelKind.PathPicker FormField.PathFilter
                                    let button = PanelKeys.button PanelKind.PathPicker
                                    let home = button "path-home"

                                    let target = button (if folder then "path-hidden" else "path-clear")

                                    let last = if folder then target else button "path-all-files"

                                    let press keys expected =
                                        presentation.Push keys
                                        presentation.WaitForFocusedMetric(expected, token)

                                    do!
                                        Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    do!
                                                        presentation.WaitFor(
                                                            (if width = 36 then "Dots+" else "Show dotfiles"),
                                                            token
                                                        )

                                                    do! presentation.WaitForFocusedMetric(tree, token)

                                                    Expect.equal
                                                        presentation.FocusedListItem
                                                        (if scenario = "parent only" then Some "../" else None)
                                                        "initial row matches the listing"

                                                    if folder then
                                                        let disabled = button "path-select-folder"
                                                        let! _ = presentation.WaitForBounds(disabled, token)
                                                        do! presentation.WaitFor("Reading local filesystem…", token)

                                                        Expect.isFalse
                                                            (ui.Targets
                                                             |> List.exists (fun target -> target.Key = disabled))
                                                            "folder selection is disabled while loading"

                                                    do! press "/" filter
                                                    do! press "\u001b[B" tree
                                                    do! press "\u001b[A" filter
                                                    do! presentation.TabToMetric(home, token)
                                                    do! press "\u001b[D" last
                                                    do! press "\u001b[C" home
                                                    do! press "\u001b[C" target
                                                    do! press "\u001b[B" tree
                                                    do! press "\u001b[A" filter
                                                    do! presentation.TabToMetric(home, token)
                                                    do! press "\u001b[C" target
                                                    do! press "/" filter
                                                    do! press "\u001b[B" tree
                                                    do! press "\u001b[A" filter
                                                    do! presentation.TabToMetric(home, token)
                                                    do! press "\u001b[C" target

                                                    if not folder then
                                                        presentation.Push "\r"
                                                        let! preferences = saved.Task.WaitAsync(token)

                                                        Expect.isNone
                                                            preferences.avatar
                                                            "Clear removes the PMX preference"
                                                })
                                            (fun () ->
                                                task {
                                                    ui.Stop()
                                                    do! running
                                                })
                                }
                    testCaseTask "TUI Avatar settings enable, switch Display live, and replace Model"
                    <| fun () ->
                        task {
                            return!
                                Fixtures.withDirectory "galatea-avatar-test-" (fun root ->
                                    task {
                                        let prefPath = Path.Combine(root, "tui.json")
                                        let assets = Directory.CreateDirectory(Path.Combine(root, "assets")).FullName
                                        let modelA = Path.Combine(assets, "model-a.pmx")
                                        let modelB = Path.Combine(assets, "model-b.pmx")
                                        writePmxFixture [ 0 ] None modelA [ 3 ] [] []
                                        writePmxFixture [ 0 ] None modelB [ 3 ] [] []
                                        let presentation = TestPresentation(width = 80, height = 24)
                                        let device = presentation.Device
                                        let createdRenderers = ConcurrentQueue<AvatarOptions * FakeRenderer>()
                                        let mutable failModelA = false
                                        File.WriteAllText(prefPath, "{broken")

                                        let created index = createdRenderers.ToArray()[index]

                                        let factory (config: AvatarOptions) invalidate =
                                            if Volatile.Read(&failModelA) && config.Model = modelA then
                                                invalidOp "missing fixture model"

                                            Model.load config.Model |> ignore

                                            let disposeFailure =
                                                if config.Model = modelB && createdRenderers.Count = 1 then
                                                    Some "fixture cleanup failure"
                                                else
                                                    None

                                            let renderer = new FakeRenderer(?disposeFailure = disposeFailure)
                                            createdRenderers.Enqueue(config, renderer)
                                            new AvatarView(config, renderer, invalidate)

                                        use peer = new ClientConnectionFixture()
                                        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 20.)

                                        let running =
                                            TestTerminalClient.runWithAvatar
                                                factory
                                                device
                                                presentation.Attachments
                                                (fun _ -> Ok())
                                                (Some prefPath)
                                                root
                                                "main"
                                                peer.Connection
                                                cancellation.Token

                                        let clearPath = PanelKeys.button PanelKind.PathPicker "path-clear"
                                        let homePath = PanelKeys.button PanelKind.PathPicker "path-home"

                                        let tree = PathPicker.listKey.terminalKey
                                        let pathEntry = PanelKeys.entry PanelKind.PathPicker FormField.PathFilter

                                        let avatarList = PanelList.SettingsFields.terminalKey

                                        let enterSettingsList () =
                                            presentation.WaitForFocusedMetric(avatarList, cancellation.Token)

                                        let shown value =
                                            presentation.WaitFor(value, cancellation.Token)

                                        let pickerRow name =
                                            Fixtures.eventually 5. name (fun () ->
                                                presentation.FocusedListItem
                                                |> Option.exists (fun item ->
                                                    item.Contains(name, StringComparison.Ordinal)))

                                        let directPath path =
                                            task {
                                                do! shown "Choose Model"
                                                do! presentation.TabToMetric("path-picker:list", cancellation.Token)
                                                presentation.Push "/"
                                                do! presentation.WaitForFocusedMetric(pathEntry, cancellation.Token)
                                                presentation.Push("\u001b[200~" + path + "\u001b[201~\r")
                                            }

                                        do!
                                            Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        do!
                                                            Fixtures.eventually 5. "client composer" (fun () ->
                                                                presentation.ScreenContains "❯ "
                                                                && presentation.ScreenContains
                                                                    "Interface preferences were not loaded")

                                                        Expect.equal
                                                            createdRenderers.Count
                                                            0
                                                            "no renderer created before configuration"

                                                        presentation.Push "/Avatar\r"
                                                        do! shown "Avatar model"

                                                        do! enterSettingsList ()

                                                        presentation.Push "\r"
                                                        do! shown "Choose Model"

                                                        do!
                                                            presentation.WaitForFocusedMetric(
                                                                tree,
                                                                cancellation.Token
                                                            )

                                                        do! pickerRow "assets/"
                                                        presentation.Push "\u001b[C"
                                                        do! shown "model-a.pmx"
                                                        presentation.Push "\u001b[D"

                                                        do!
                                                            presentation.WaitForAbsent(
                                                                "model-a.pmx",
                                                                cancellation.Token
                                                            )

                                                        presentation.Push "\r"
                                                        do! shown "model-a.pmx"
                                                        presentation.Push "\u001b[1;3D"

                                                        do!
                                                            presentation.WaitForAbsent(
                                                                "model-a.pmx",
                                                                cancellation.Token
                                                            )

                                                        presentation.Push "\u001b[1;3C"
                                                        do! shown "model-a.pmx"
                                                        presentation.Push "\u007f"

                                                        do!
                                                            presentation.WaitForAbsent(
                                                                "model-a.pmx",
                                                                cancellation.Token
                                                            )

                                                        do! pickerRow "assets/"
                                                        presentation.Push "\u001b[1;3D"
                                                        do! shown "model-a.pmx"

                                                        do!
                                                            presentation.WaitForFocusedMetric(
                                                                tree,
                                                                cancellation.Token
                                                            )

                                                        do! pickerRow "model-a.pmx"
                                                        presentation.Push "\r"

                                                        do!
                                                            Fixtures.eventually 5. "avatar enabled" (fun () ->
                                                                createdRenderers.Count = 1
                                                                && (presentation.FocusedListItem
                                                                    |> Option.exists (fun row ->
                                                                        row.Contains "Avatar model")))

                                                        let savedA =
                                                            ClientPreferences.load prefPath
                                                            |> Result.defaultWith failtest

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

                                                        let savedAvatar () =
                                                            ClientPreferences.load prefPath
                                                            |> Result.defaultWith failtest
                                                            |> _.avatar

                                                        let liveRenderer = snd (created 0)

                                                        do!
                                                            Fixtures.eventually
                                                                5.
                                                                "hot-enabled avatar renders frame"
                                                                (fun () ->
                                                                    liveRenderer.Count > 0
                                                                    && presentation.ScreenContains "AAAAAAAA")

                                                        do! pickerRow "Avatar model"
                                                        presentation.Push "\u001b[B"
                                                        do! pickerRow "Avatar display"
                                                        presentation.Push "\u001b[C"
                                                        do! pickerRow "chars"
                                                        presentation.Push "\u001b[C"
                                                        do! pickerRow "pixel"
                                                        presentation.Push "\u001b[C"
                                                        do! shown "braille"

                                                        do!
                                                            Fixtures.eventually
                                                                5.
                                                                "full backdrop renders Braille under Config"
                                                                (fun () ->
                                                                    liveRenderer.Request.State.Mode =
                                                                        (AvatarRenderMode.Cell CellDisplay.Braille)
                                                                    && presentation.ScreenContains "⣿⣿⣿⣿"
                                                                    && presentation.ScreenContains "◇ Config")

                                                        Expect.equal
                                                            (savedAvatar () |> Option.map _.Display)
                                                            (Some(AvatarDisplay.Cell CellDisplay.Braille))
                                                            "display persisted"

                                                        Expect.isFalse
                                                            (presentation.ScreenContains "Edit · Display")
                                                            "arrow stepping keeps Display in the list"

                                                        presentation.Push "\u001b"

                                                        do!
                                                            presentation.WaitForFocusedRegion(
                                                                "composer",
                                                                cancellation.Token
                                                            )

                                                        do!
                                                            Fixtures.eventually
                                                                5.
                                                                "Braille remains full terminal after Config closes"
                                                                (fun () ->
                                                                    liveRenderer.Request.Columns = 120
                                                                    && liveRenderer.Request.Rows = 40
                                                                    && presentation.ScreenContains "⣿⣿⣿⣿")

                                                        Expect.equal
                                                            createdRenderers.Count
                                                            1
                                                            "Display reuses the renderer"

                                                        Expect.isFalse
                                                            liveRenderer.Disposed
                                                            "renderer stays alive after the display edit"

                                                        presentation.Push "/Avatar\r"
                                                        do! shown "Avatar model"
                                                        do! enterSettingsList ()
                                                        do! pickerRow "Avatar model"
                                                        presentation.Push "\r"
                                                        do! shown "Choose Model"

                                                        do! directPath modelB

                                                        do!
                                                            Fixtures.eventually
                                                                5.
                                                                "replacement renderer created and previous renderer disposed"
                                                                (fun () ->
                                                                    createdRenderers.Count = 2
                                                                    && liveRenderer.Disposed)

                                                        Expect.equal
                                                            (fst (created 1)).Model
                                                            modelB
                                                            "replacement renderer loads new model"

                                                        Expect.equal
                                                            (fst (created 1)).Display
                                                            (AvatarDisplay.Cell CellDisplay.Braille)
                                                            "replacement renderer retains display"

                                                        // Clear Model path -> disables avatar and disposes the renderer.
                                                        do!
                                                            presentation.WaitForNoBounds(
                                                                clearPath,
                                                                cancellation.Token
                                                            )

                                                        presentation.Push "\r"

                                                        do!
                                                            Fixtures.eventually
                                                                5.
                                                                "model picker for clearing"
                                                                (fun () -> presentation.ScreenContains "Choose Model")

                                                        do!
                                                            presentation.WaitForFocusedMetric(
                                                                tree,
                                                                cancellation.Token
                                                            )

                                                        presentation.Push "\u001b[H\u001b[A"

                                                        do!
                                                            presentation.WaitForFocusedMetric(
                                                                pathEntry,
                                                                cancellation.Token
                                                            )

                                                        do! presentation.TabToMetric(homePath, cancellation.Token)

                                                        presentation.Push "\u001b[C"

                                                        do!
                                                            presentation.WaitForFocusedMetric(
                                                                clearPath,
                                                                cancellation.Token
                                                            )

                                                        presentation.Push "\r"

                                                        do!
                                                            shown
                                                                "Avatar renderer cleanup failed: fixture cleanup failure"

                                                        do! shown "Avatar model"

                                                        Expect.isTrue
                                                            (snd (created 1)).Disposed
                                                            "clearing disposes the renderer"

                                                        let cleared =
                                                            ClientPreferences.load prefPath
                                                            |> Result.defaultWith failtest

                                                        Expect.isNone cleared.avatar "tui.json cleared on disable"

                                                        // Failure recovery: failing factory keeps saved model editable so user can fix and recover.
                                                        Volatile.Write(&failModelA, true)
                                                        presentation.Push "\r"

                                                        do!
                                                            Fixtures.eventually
                                                                5.
                                                                "model picker for failure case"
                                                                (fun () -> presentation.ScreenContains "Choose Model")

                                                        do! directPath modelA

                                                        do!
                                                            Fixtures.eventually
                                                                5.
                                                                "init failure reported while Avatar stays visible"
                                                                (fun () ->
                                                                    presentation.ScreenContains
                                                                        "Avatar disabled: missing fixture model"
                                                                    && presentation.ScreenContains "Avatar")

                                                        Volatile.Write(&failModelA, false)
                                                        presentation.Push "\r"

                                                        do!
                                                            Fixtures.eventually
                                                                5.
                                                                "model picker for recovery"
                                                                (fun () -> presentation.ScreenContains "Choose Model")

                                                        do! directPath modelB

                                                        do!
                                                            Fixtures.eventually 5. "renderer recovered" (fun () ->
                                                                createdRenderers.Count = 3)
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
                        }
                ]
        ]
