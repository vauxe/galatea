module Galatea.App.AvatarTests

open System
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

let private options =
    { Model = Path.Combine(Path.GetTempPath(), "avatar-test.pmx")
      Toons = None
      Materials = None
      Motion = None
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
          Weights = [| 1.f |]
          Sdef = None }

    { Name = "synthetic"
      SourceSha256 = None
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

let private writePmxWithSdef
    (sdef: Sdef option)
    path
    (ranges: int list)
    (morphEntries: int list)
    (texture: string option)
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
    writer.Write(if texture.IsSome then 1 else 0)
    texture |> Option.iter text
    writer.Write ranges.Length

    for count in ranges do
        text "material"
        text ""
        floats [ 1.f; 1.f; 1.f; 1.f; 0.f; 0.f; 0.f; 0.f; 0.f; 0.f; 0.f ]
        writer.Write 1uy // Double-sided.
        floats [ 0.f; 0.f; 0.f; 1.f; 1.f ]
        writer.Write(if texture.IsSome then 0 else -1)
        writer.Write -1
        writer.Write 0uy
        writer.Write 0uy
        writer.Write(if texture.IsSome then 0 else -1) // Share albedo and Toon.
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

let private writePmx path ranges morphs texture =
    writePmxWithSdef None path ranges morphs texture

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
    task {
        return!
            temporary (fun root ->
                task {
                    let path = Path.Combine(root, "tui.json")

                    ClientPreferences.save
                        path
                        { preferences with
                            avatar =
                                if enabled then
                                    Some(defaultArg preferences.avatar options)
                                else
                                    None }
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

let private withClientPreferences preferences enabled fail check =
    task { return! withClientAttached ignore preferences enabled fail check }

let private withClient enabled fail check =
    task { return! withClientPreferences ClientPreferences.defaults enabled fail check }

let tests =
    testList
        "avatar"
        [ testList
              "unit"
              [ testCase "SDEF preserves joint volume and rigid endpoint transforms"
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
                    let p, n = skinning.Transform(vertex, vertex.Position)
                    Expect.isTrue (Vector3.Distance(p, Vector3.UnitX) < 0.00001f) "spherical twist retains radius"
                    Expect.equal (skinning.Position(vertex, vertex.Position)) p "position-only deformation agrees"
                    Expect.isTrue (Vector3.Distance(n, Vector3.UnitY) < 0.00001f) "normal follows spherical rotation"

                    let linear, _ = skinning.Transform({ vertex with Sdef = None }, vertex.Position)

                    Expect.isTrue (abs (linear.Length() - 0.5f) < 0.00001f) "linear fixture exhibits the volume loss"

                    for weight in [ 0.f; 1.f ] do
                        let v =
                            { vertex with
                                Weights = [| weight; 1.f - weight |] }

                        let actual, _ = skinning.Transform(v, v.Position)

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

                    let actual, _ =
                        Skinning.Evaluator([| transform; transform |]).Transform(offset, offset.Position)

                    Expect.isTrue
                        (Vector3.Distance(actual, Vector3.Transform(offset.Position, transform)) < 0.00001f)
                        "equal transforms preserve the authored control points"

                    Expect.throws
                        (fun () -> Skinning.rotation (Matrix4x4.CreateScale 2.f) |> ignore)
                        "scaled SDEF transforms are explicit failures"
                testCase "options reject ambiguous fields paths and rates"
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
                          JsonSerializer.Serialize
                              {| model = options.Model
                                 display = "window" |}
                          JsonSerializer.Serialize
                              {| model = options.Model
                                 display = "terminal" |}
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
                        (60., 60., AvatarLighting.Studio)
                        "rate and lighting defaults"

                    let uncapped =
                        { options with
                            RenderFps = 0.
                            OutputFps = 0. }

                    Expect.equal
                        (AvatarOptions.toJson (Some uncapped) |> AvatarOptions.parse)
                        (Some uncapped)
                        "explicit zero preserves uncapped rates"
                testCase "texture budget admits the exact total and rejects additional maps"
                <| fun () ->
                    let budget = TextureBudget()
                    budget.Reserve 33554432L
                    budget.Reserve 33554432L
                    Expect.throwsT<InvalidOperationException> (fun () -> budget.Reserve 1L) "combined pixel budget"
                    Expect.throwsT<InvalidOperationException> (fun () -> budget.Reserve -1L) "negative allocation"
                    budget.Reserve 0L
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
                          Colliders = [||] }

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
                                 Radius = 0.15f } |] }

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
                                            {| version = 1
                                               modelSha256 = digest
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
                                          json.Replace("\"version\":1", "\"version\":1,\"version\":1")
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
                                [| for name in [ "まばたき"; "びっくり"; "なごみ"; "お"; "ω"; "あ" ] ->
                                       { Name = name; Offsets = [||] } |] }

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

                                    writePmxWithSdef (Some control) path [ 3 ] [] None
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
                                        None

                                    return
                                        Expect.throws
                                            (fun () -> Model.load path |> ignore)
                                            "bad control rejected before GPU upload"
                                })

                    }
                testCaseTask
                    "versioned material profiles bind exact PMX bytes and disambiguate duplicate material names"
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
                                            {| version = 2
                                               model = loaded.Name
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

                                    let settings =
                                        MaterialProfile.load loaded (Some true) (Some profilePath) |> Option.get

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
                                    let toon = MaterialProfile.load loaded (Some true) (Some profilePath) |> Option.get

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

                                    let paint =
                                        MaterialProfile.load loaded (Some true) (Some profilePath) |> Option.get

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

                                    let studio =
                                        MaterialProfile.load loaded (Some true) (Some profilePath) |> Option.get

                                    Expect.equal
                                        studio.Lighting[12..13]
                                        [| 0.9f; 0.2f |]
                                        "explicit studio reflection and angular radius"

                                    for samples in [ 0; 8; 16 ] do
                                        File.WriteAllText(
                                            profilePath,
                                            extended.Replace(
                                                "\"key\":1.2",
                                                sprintf "\"key\":1.2,\"shadowSamples\":%d" samples
                                            )
                                        )

                                        let sampled =
                                            MaterialProfile.load loaded (Some true) (Some profilePath) |> Option.get

                                        Expect.equal
                                            sampled.Lighting[14]
                                            (float32 samples)
                                            "explicit emitter sample count"

                                    let reject name (content: string) =
                                        File.WriteAllText(profilePath, content)

                                        Expect.throws
                                            (fun () ->
                                                MaterialProfile.load loaded (Some true) (Some profilePath) |> ignore)
                                            name

                                    reject "wrong model fingerprint" (json.Replace(digest, String.replicate 64 "0"))

                                    reject
                                        "unknown root field"
                                        (json.Replace("\"version\":2", "\"version\":2,\"extra\":0"))

                                    reject
                                        "duplicate root field"
                                        (json.Replace("\"version\":2", "\"version\":2,\"version\":2"))

                                    reject "unknown version" (json.Replace("\"version\":2", "\"version\":3"))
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

                                    for field, value in
                                        [ "reflection", "-0.1"
                                          "reflection", "4.1"
                                          "sourceRadius", "-0.1"
                                          "sourceRadius", "0.36"
                                          "shadowSamples", "-1"
                                          "shadowSamples", "4"
                                          "shadowSamples", "8.5"
                                          "shadowSamples", "32" ] do
                                        reject
                                            "invalid studio lighting range"
                                            (json.Replace("\"key\":1.2", "\"key\":1.2,\"" + field + "\":" + value))

                                    reject "oversized profile" (String.replicate (1024 * 1024 + 1) " ")
                                    File.WriteAllText(profilePath, json)

                                    Expect.throws
                                        (fun () ->
                                            MaterialProfile.load
                                                { loaded with SourceSha256 = None }
                                                (Some true)
                                                (Some profilePath)
                                            |> ignore)
                                        "unidentified model cannot use a pinned profile"

                                    let legacy =
                                        JsonSerializer.Serialize
                                            {| model = loaded.Name
                                               lighting = lighting
                                               materials =
                                                {| material =
                                                    {| roughness = 0.4f
                                                       metalness = 0.f
                                                       reflectance = 0.03f
                                                       wrap = 0.2f
                                                       authoredBlend = 0.25f |} |} |}

                                    File.WriteAllText(profilePath, legacy)
                                    let old = MaterialProfile.load loaded (Some true) (Some profilePath) |> Option.get

                                    Expect.equal
                                        old.Materials[0].Surface
                                        old.Materials[1].Surface
                                        "legacy name mapping is preserved"

                                    return
                                        Expect.equal
                                            old.Materials[0].Surface
                                            [| 0.4f; 0.f; 0.03f; 0.2f; 0.f; 0.25f; 1.f; 0.f |]
                                            "legacy optical values are preserved"
                                })

                    }
                testCaseTask "texture decoding preserves RGBA and rejects oversized dimensions before decoding"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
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
                                    let budget = TextureBudget()
                                    let image = TextureImage.load budget 8192 path
                                    Expect.equal (image.Width, image.Height) (2, 1) "dimensions"
                                    Expect.equal image.Pixels[0] (Rgba32(255uy, 0uy, 0uy, 255uy)) "red pixel"
                                    Expect.equal image.Pixels[1] (Rgba32(0uy, 0uy, 255uy, 255uy)) "blue pixel"

                                    Expect.throwsT<InvalidOperationException>
                                        (fun () -> TextureImage.load budget 1 path |> ignore)
                                        "dimension admission"

                                    budget.Reserve(67108864L - 2L)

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
                testCaseTask "transparent albedo retains alpha while shared Toon uses a budgeted opaque copy"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let texturePath = Path.Combine(root, "transparent.tga")
                                    let header = Array.zeroCreate<byte> 18
                                    header[2] <- 2uy
                                    header[12] <- 1uy
                                    header[14] <- 1uy
                                    header[16] <- 32uy
                                    header[17] <- 8uy
                                    File.WriteAllBytes(texturePath, Array.append header [| 30uy; 20uy; 10uy; 128uy |])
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
                                    budget.Reserve(67108864L - 2L)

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

                                    ClientPreferences.save path initial |> Result.defaultWith failtest
                                    let loaded = ClientPreferences.load path |> Result.defaultWith failtest

                                    ClientPreferences.save path { loaded with simpleSymbols = true }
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
                                                        "call-avatar",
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
                                                renderer.Request.Rows = 14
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

                                        do!
                                            waitFor "avatar and draft restored" (fun () ->
                                                device.Contains "AAAAAAAA" && List.forall device.Contains lines)

                                        device.Push "\u0003"

                                        do!
                                            waitFor "draft cleared" (fun () ->
                                                editorHeight () = Some 1
                                                && renderer.Request.Rows = initialRows
                                                && not (device.Contains "draft-line-1"))

                                        paste (String.replicate 500 "x")

                                        do!
                                            waitFor "automatic wrapping uses six rows" (fun () ->
                                                editorHeight () = Some 6)

                                        device.Push "\u0003"

                                        return!
                                            waitFor "stage regains space after clearing" (fun () ->
                                                editorHeight () = Some 1 && renderer.Request.Rows = initialRows)

                                    })

                    }
                testCaseTask "renderer failure leaves the real conversation usable"
                <| fun () ->
                    task {
                        do!
                            withClient true true (fun device peer _ _ token ->
                                task {
                                    return!
                                        task {
                                            try
                                                do!
                                                    waitFor "avatar failure" (fun () ->
                                                        device.Contains "Avatar disabled")

                                            with error ->
                                                failtestf "%s. Screen: %s" error.Message device.Text

                                            do!
                                                peer.Notify(
                                                    Notification.Delta(
                                                        "main",
                                                        "call-after-failure",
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
                                        14
                                        "TopCameo caps height to preserve conversation space"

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

                                    do! key "\u001bOP" (fun state -> state.Composition = Composition.Close)

                                    do! key "\u001bOQ" (fun state -> state.Composition = Composition.Full)

                                    do! key "\u001bOR" (fun state -> state.Action = Galatea.Avatar.Action.Wave)

                                    do! key "\u001bOS" (fun state -> state.Expression = Expression.Happy)

                                    do! key "\u001b[15~" (fun state -> state.Action = Galatea.Avatar.Action.Dance)

                                    do! key "\u001b[17~" (fun state -> state.Light = 1)
                                    device.Push "\u001b[18~"
                                    do! waitFor "paused clock" (fun () -> not renderer.Request.Animating)
                                    device.Push "\u001b[18~"
                                    do! waitFor "resumed clock" (fun () -> renderer.Request.Animating)

                                    do! key "\u001b[19~" (fun state -> state.Composition = Composition.UpperBody)

                                    device.Push "\u001b[20~"

                                    do! waitFor "renderer help" (fun () -> device.Contains "Renderer: Synthetic GPU")

                                    device.Push "\u001b[20~"

                                    do!
                                        waitFor "help closed" (fun () ->
                                            not (device.Contains "Renderer: Synthetic GPU"))


                                    do!
                                        key "\u001b[<0;21;4M\u001b[<0;21;4m" (fun state ->
                                            state.Action = Galatea.Avatar.Action.Nod && state.Gaze <> Vector2.Zero)


                                    do!
                                        key "\u001b[<0;25;11M\u001b[<0;25;11m" (fun state ->
                                            state.Action = Galatea.Avatar.Action.Wave)

                                    device.Push "\u001b[<0;3;12M\u001b[<0;3;12m\u001b[1;3C"

                                    do! waitFor "focused keyboard pan" (fun () -> renderer.Request.State.Pan.X > 0.f)


                                    Expect.equal
                                        renderer.Request.State.Action
                                        Galatea.Avatar.Action.Wave
                                        "background does not trigger a greeting"

                                    device.Push "\r appended"

                                    return!
                                        waitFor "return to composer" (fun () ->
                                            device.Contains "retained draft appended")

                                })

                    }
                testCaseTask "panels use the full terminal"
                <| fun () ->
                    task {
                        do!
                            withClientPreferences ClientPreferences.defaults true false (fun device _ _ _ _ ->
                                task {
                                    do! waitFor "avatar frame" (fun () -> device.Contains "AAAAAAAA")
                                    device.Push "\u0010settings\r"

                                    do!
                                        waitFor "settings replace avatar" (fun () ->
                                            device.Contains "Settings" && not (device.Contains "AAAAAAAA"))

                                    device.Push "\u001b"
                                    return! waitFor "avatar restored" (fun () -> device.Contains "AAAAAAAA")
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

                    } ] ]
