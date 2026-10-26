module Galatea.App.AvatarTests

open System
open System.Diagnostics
open System.IO
open System.Numerics
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui

let private options =
    { Model = Path.Combine(Path.GetTempPath(), "avatar-test.pmx")
      Toons = None
      Materials = None
      Gpu = None
      Lighting = AvatarLighting.Studio
      RenderFps = 60.
      OutputFps = 60. }

let private model =
    let vertex position =
        { Position = position
          Normal = Vector3.UnitY
          UV = Vector2.Zero
          Bones = [| 0 |]
          Weights = [| 1.f |] }

    { Name = "synthetic"
      Vertices = [| vertex (Vector3(-2.f, 1.f, -1.f)); vertex (Vector3(2.f, 11.f, 3.f)) |]
      Indices = [||]
      Textures = [||]
      Materials = [||]
      Bones = [||]
      Morphs = [||]
      Height = 10.f }

let private bone name position parent =
    { Name = name
      Position = position
      Parent = parent
      RotationSource = -1
      RotationWeight = 0.f }

let private waitFor description condition =
    let until = DateTime.UtcNow.AddSeconds 5.

    while not (condition ()) do
        if DateTime.UtcNow > until then
            failtest ("Timeout: " + description)

        Thread.Sleep 10

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-avatar-test-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore

    try
        action root
    finally
        Directory.Delete(root, true)

type private FakeRenderer(?fail: bool) =
    let mutable disposed = false
    let mutable speaking = false
    let mutable count = 0
    let gate = obj ()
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
            let frame = new CellFrame(request.Columns, request.Rows)
            let data = frame.Buffer

            for i in 0 .. request.Columns * request.Rows - 1 do
                data[i * 5] <- uint32 'A'
                data[i * 5 + 1] <- 0xffffffu
                data[i * 5 + 2] <- 0u
                data[i * 5 + 3] <- if i % request.Columns < 10 then 0u else 1u

                data[i * 5 + 4] <-
                    BitConverter.SingleToUInt32Bits(if i / request.Columns < request.Rows / 2 then 9.f else 3.f)

            frame

        member _.Pan(_, _, dx, dy, state) =
            { state with
                Pan = state.Pan + Vector3(float32 dx, float32 dy, 0.f) }

        member _.Dispose() = Volatile.Write(&disposed, true)

let private withClientAttached attach preferences enabled fail check =
    temporary (fun root ->
        let path = Path.Combine(root, "tui.json")

        ClientPreferences.save
            path
            { preferences with
                avatar = if enabled then Some options else None }
        |> Result.defaultWith failtest

        let device = TestTerminalDevice(100, 45)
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

        try
            waitFor "client composer" (fun () -> device.Contains "Message Galatea")
            check device peer renderer (fun () -> created) cancellation.Token
        finally
            cancellation.Cancel()
            running.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()

        if enabled then
            Expect.isTrue renderer.Disposed "worker joined before renderer disposal")

let private withClientPreferences preferences enabled fail check =
    withClientAttached ignore preferences enabled fail check

let private withClient enabled fail check =
    withClientPreferences ClientPreferences.defaults enabled fail check

let tests =
    testList
        "avatar"
        [ testList
              "unit"
              [ testCase "options reject ambiguous fields paths and rates"
                <| fun () ->
                    Expect.throws
                        (fun () -> AvatarOptions.validate { options with Model = "relative.pmx" } |> ignore)
                        "absolute model"

                    for rate in [ -1.; 0.5; Double.NaN; Double.PositiveInfinity ] do
                        Expect.throws
                            (fun () -> AvatarOptions.validate { options with RenderFps = rate } |> ignore)
                            "bounded finite rate"

                    for json in
                        [ "{\"model\":\"x\",\"model\":\"y\"}"
                          "{\"unexpected\":1}"
                          JsonSerializer.Serialize
                              {| model = options.Model
                                 poses = "ignored" |}
                          "[]" ] do
                        use document = JsonDocument.Parse json
                        Expect.throws (fun () -> AvatarOptions.parse document.RootElement |> ignore) "strict options"

                    let saved = AvatarOptions.toJson (Some options)
                    Expect.equal (AvatarOptions.parse saved) (Some options) "round trip"

                    let authored =
                        { options with
                            Lighting = AvatarLighting.Authored }

                    Expect.equal
                        (AvatarOptions.toJson (Some authored) |> AvatarOptions.parse)
                        (Some authored)
                        "authored lighting"

                    Expect.throws
                        (fun () ->
                            AvatarOptions.validate
                                { authored with
                                    Materials = Some options.Model }
                            |> ignore)
                        "profile needs studio"

                    use minimal =
                        JsonDocument.Parse(JsonSerializer.Serialize {| model = options.Model |})

                    let defaults = AvatarOptions.parse minimal.RootElement |> Option.get

                    Expect.equal
                        (defaults.RenderFps, defaults.OutputFps, defaults.Lighting)
                        (0., 0., AvatarLighting.Studio)
                        "prototype rate and lighting defaults"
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
                testCase "unbound bones keep rest rotations while standard mouth binding animates"
                <| fun () ->
                    let source =
                        { model with
                            Bones =
                                [| bone "root" Vector3.Zero -1
                                   bone "ツインテ" Vector3.UnitY 0
                                   bone "右人指１" Vector3.One 0 |]
                            Morphs = [| { Name = "あ"; Offsets = [||] }; { Name = "custom"; Offsets = [||] } |] }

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
                testCase "frame acceptance rejects obsolete discrete intent and frozen time"
                <| fun () ->
                    let request =
                        { State = Scene.initial
                          Columns = 80
                          Rows = 20
                          Animating = false
                          InputChangedAt = 0L }

                    Expect.isFalse (FrameAcceptance.accepts request { request with Columns = 81 }) "resize"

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
                    Expect.equal (AvatarView.Height(80, 27, 15)) 0 "hide before shrinking the composer" ]
          testList
              "integration"
              [ testCase "texture decoding preserves RGBA and rejects oversized dimensions before decoding"
                <| fun () ->
                    temporary (fun root ->
                        let path = Path.Combine(root, "two-pixels.bmp")
                        use output = File.Create path
                        use writer = new BinaryWriter(output)
                        writer.Write([| byte 'B'; byte 'M' |])
                        writer.Write(62)
                        writer.Write(0)
                        writer.Write(54)
                        writer.Write(40)
                        writer.Write(2)
                        writer.Write(1)
                        writer.Write(1s)
                        writer.Write(24s)

                        for value in [ 0; 8; 0; 0; 0; 0 ] do
                            writer.Write(value)

                        writer.Write([| 0uy; 0uy; 255uy; 255uy; 0uy; 0uy; 0uy; 0uy |])
                        writer.Flush()
                        output.Dispose()
                        let image = TextureImage.load 8192 path
                        Expect.equal (image.Width, image.Height) (2, 1) "dimensions"
                        Expect.equal image.Pixels[0] (Rgba32(255uy, 0uy, 0uy, 255uy)) "red pixel"
                        Expect.equal image.Pixels[1] (Rgba32(0uy, 0uy, 255uy, 255uy)) "blue pixel"

                        Expect.throwsT<InvalidOperationException>
                            (fun () -> TextureImage.load 1 path |> ignore)
                            "dimension admission"

                        File.WriteAllBytes(path, [| 0uy; 1uy |])
                        Expect.throws (fun () -> TextureImage.load 8192 path |> ignore) "invalid texture")
                testCase "avatar configuration survives unrelated preference saves"
                <| fun () ->
                    temporary (fun root ->
                        let path = Path.Combine(root, "tui.json")

                        let initial =
                            { ClientPreferences.defaults with
                                avatar = Some options }

                        ClientPreferences.save path initial |> Result.defaultWith failtest
                        let loaded = ClientPreferences.load path |> Result.defaultWith failtest

                        ClientPreferences.save path { loaded with mouseAutoCopy = false }
                        |> Result.defaultWith failtest

                        Expect.equal
                            ((ClientPreferences.load path |> Result.defaultWith failtest).avatar)
                            (Some options)
                            "startup options preserved")
                testCase "disabled avatar never creates a renderer"
                <| fun () ->
                    withClient false false (fun _ _ _ created _ ->
                        Expect.equal (created ()) 0 "ordinary TUI has no GPU dependency")
                testCase "real conversation receives streaming text alongside avatar and survives resize"
                <| fun () ->
                    withClient true false (fun device peer renderer created token ->
                        waitFor "avatar frame" (fun () -> device.Contains "AAAAAAAA")
                        Expect.equal (created ()) 1 "one worker per client"

                        peer
                            .Notify(Notification.Delta("main", "call-avatar", false, "Actual backend stream"), token)
                            .GetAwaiter()
                            .GetResult()

                        waitFor "backend stream" (fun () -> device.Contains "Actual backend stream")
                        waitFor "stream animation" (fun () -> renderer.Speaking)
                        device.Push "draft remains"
                        waitFor "draft" (fun () -> device.Contains "draft remains")
                        device.Resize(80, 21)

                        waitFor "small window" (fun () ->
                            not (device.Contains "AAAAAAAA") && device.Contains "draft remains")

                        device.Resize(100, 45)

                        waitFor "restored avatar" (fun () ->
                            device.Contains "AAAAAAAA" && device.Contains "draft remains"))
                testCase "multiline and wrapped drafts retain editor space beside the avatar"
                <| fun () ->
                    let mutable app: UiApp option = None

                    withClientAttached
                        (fun value -> app <- Some value)
                        ClientPreferences.defaults
                        true
                        false
                        (fun device _ renderer _ _ ->
                            waitFor "avatar frame" (fun () -> device.Contains "AAAAAAAA")
                            let initialRows = renderer.Request.Rows

                            let editorHeight () =
                                app.Value.Bounds ComposerControl.Editor.key |> Option.map _.Height

                            let lines = [ for i in 1..6 -> sprintf "draft-line-%d" i ]

                            let paste text =
                                device.Push("\u001b[200~" + text + "\u001b[201~")

                            paste (String.concat "\n" lines)

                            waitFor "six visible input rows" (fun () ->
                                editorHeight () = Some 6 && List.forall device.Contains lines)

                            Expect.isLessThan renderer.Request.Rows initialRows "avatar yields space to the editor"
                            device.Resize(80, 27)

                            waitFor "small window keeps six input rows" (fun () ->
                                not (device.Contains "AAAAAAAA")
                                && editorHeight () = Some 6
                                && List.forall device.Contains lines)

                            device.Resize(100, 45)

                            waitFor "avatar and draft restored" (fun () ->
                                device.Contains "AAAAAAAA" && List.forall device.Contains lines)

                            device.Push "\u0003"

                            waitFor "draft cleared" (fun () ->
                                editorHeight () = Some 1
                                && renderer.Request.Rows = initialRows
                                && not (device.Contains "draft-line-1"))

                            paste (String.replicate 500 "x")
                            waitFor "automatic wrapping uses six rows" (fun () -> editorHeight () = Some 6)
                            device.Push "\u0003"

                            waitFor "stage regains space after clearing" (fun () ->
                                editorHeight () = Some 1 && renderer.Request.Rows = initialRows))
                testCase "renderer failure leaves the real conversation usable"
                <| fun () ->
                    withClient true true (fun device peer _ _ token ->
                        try
                            waitFor "avatar failure" (fun () -> device.Contains "Avatar disabled")
                        with error ->
                            failtestf "%s. Screen: %s" error.Message device.Text

                        peer
                            .Notify(
                                Notification.Delta("main", "call-after-failure", false, "Backend still works"),
                                token
                            )
                            .GetAwaiter()
                            .GetResult()

                        waitFor "backend after GPU failure" (fun () -> device.Contains "Backend still works")
                        device.Push "usable draft"
                        waitFor "composer after GPU failure" (fun () -> device.Contains "usable draft"))
                testCase "prototype actions and picking coexist with the real composer"
                <| fun () ->
                    withClient true false (fun device _ renderer _ _ ->
                        waitFor "avatar stage" (fun () -> device.Contains "AAAAAAAA")
                        Expect.equal renderer.Request.Rows 33 "normal composer retains its space"
                        device.Push "retained draft"
                        waitFor "draft" (fun () -> device.Contains "retained draft")

                        let key bytes predicate =
                            device.Push bytes
                            waitFor "avatar action" (fun () -> predicate renderer.Request.State)
                            Expect.isTrue (device.Contains "retained draft") "avatar controls preserve the draft"

                        key "\u001bOP" (fun state -> state.Composition = Composition.Close)
                        key "\u001bOQ" (fun state -> state.Composition = Composition.Full)
                        key "\u001bOR" (fun state -> state.Action = Galatea.Avatar.Action.Wave)
                        key "\u001bOS" (fun state -> state.Expression = Expression.Happy)
                        key "\u001b[15~" (fun state -> state.Action = Galatea.Avatar.Action.Dance)
                        key "\u001b[17~" (fun state -> state.Light = 1)
                        device.Push "\u001b[18~"
                        waitFor "paused clock" (fun () -> not renderer.Request.Animating)
                        device.Push "\u001b[18~"
                        waitFor "resumed clock" (fun () -> renderer.Request.Animating)
                        key "\u001b[19~" (fun state -> state.Composition = Composition.UpperBody)
                        device.Push "\u001b[20~"
                        waitFor "renderer help" (fun () -> device.Contains "Renderer: Synthetic GPU")
                        device.Push "\u001b[20~"
                        waitFor "help closed" (fun () -> not (device.Contains "Renderer: Synthetic GPU"))
                        // Pick different screen positions to avoid double-click reset.
                        key "\u001b[<0;21;10M\u001b[<0;21;10m" (fun state ->
                            state.Action = Galatea.Avatar.Action.Nod && state.Gaze <> Vector2.Zero)

                        key "\u001b[<0;25;30M\u001b[<0;25;30m" (fun state -> state.Action = Galatea.Avatar.Action.Wave)
                        device.Push "\u001b[<0;3;12M\u001b[<0;3;12m\u001b[1;3C"
                        waitFor "focused keyboard pan" (fun () -> renderer.Request.State.Pan.X > 0.f)

                        Expect.equal
                            renderer.Request.State.Action
                            Galatea.Avatar.Action.Wave
                            "background does not trigger a greeting"

                        device.Push "\r appended"
                        waitFor "return to composer" (fun () -> device.Contains "retained draft appended"))
                testCase "custom client shortcuts take priority and panels use the full terminal"
                <| fun () ->
                    let preferences =
                        { ClientPreferences.defaults with
                            bindings =
                                ClientPreferences.defaults.bindings.Add(
                                    KeyActionId.ApplicationSettings,
                                    [ "F4"; "Alt+Right" ]
                                ) }

                    withClientPreferences preferences true false (fun device _ renderer _ _ ->
                        waitFor "avatar frame" (fun () -> device.Contains "AAAAAAAA")
                        device.Push "\u001bOS"

                        waitFor "settings replace avatar" (fun () ->
                            device.Contains "Settings" && not (device.Contains "AAAAAAAA"))

                        Expect.equal renderer.Request.State.Expression Expression.Neutral "client binding wins"
                        device.Push "\u001b"
                        waitFor "avatar restored" (fun () -> device.Contains "AAAAAAAA")
                        device.Push "\u001b[<0;3;12M\u001b[<0;3;12m\u001b[1;3C"

                        waitFor "application shortcut overrides canvas pan" (fun () ->
                            device.Contains "Settings" && not (device.Contains "AAAAAAAA"))

                        Expect.equal renderer.Request.State.Pan Vector3.Zero "global shortcut does not move the camera")
                testCase "frame metrics count written avatar frames and omit hidden or repeated frames"
                <| fun () ->
                    temporary (fun root ->
                        let path = Path.Combine(root, "metrics.json")
                        use cells = new CellFrame(1, 1)
                        let now = Stopwatch.GetTimestamp()

                        let frame =
                            { Request =
                                { State = Scene.initial
                                  Columns = 1
                                  Rows = 1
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

                        use document = JsonDocument.Parse(File.ReadAllText path)

                        Expect.equal
                            (document.RootElement.GetProperty("completedFrames").GetInt32())
                            1
                            "only newly written visible frames counted")
                testCase "cancellation during layout does not turn focus notification into failure"
                <| fun () ->
                    temporary (fun root ->
                        let device = TestTerminalDevice(100, 45)
                        use peer = new ClientConnectionFixture()
                        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                        let mutable prepared = false

                        let attach (ui: UiApp) =
                            ui.BeforeFrame <-
                                fun () ->
                                    prepared <- true
                                    cancellation.Cancel()

                        TerminalClient.runWithAvatar
                            (fun _ _ -> failtest "disabled avatar must not initialize")
                            device
                            attach
                            (fun _ -> Ok())
                            None
                            root
                            "main"
                            peer.Connection
                            cancellation.Token
                        |> fun running -> running.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()

                        Expect.isTrue prepared "cancellation occurred inside layout before focus notification") ] ]
