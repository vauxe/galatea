module Galatea.App.MilestoneFiveAvatarTests

open System
open System.IO
open System.IO.Compression
open System.Numerics
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open SkiaSharp
open Galatea.Avatar
open Galatea.Terminal

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%s" error

let private refused result =
    Expect.isError result "external input must be refused"

let private input =
    { NowSeconds = 0.
      WindowFocused = true
      Connected = true
      HasError = false
      HasDestructiveConfirm = false
      HasQuestion = false
      HasSetupPrompt = false
      IsThinking = false
      IsRunningTool = false
      IsExploringWebOrMcp = false
      IsStreaming = false
      StreamingChunkCount = 0
      IsTypingComposer = false
      IsBrowsingPanel = false
      ContextPressure = 0.f
      LastTurnDurationSeconds = 0.
      LastTurnToolCount = 0
      CompletedTurnRevision = 0
      CompactCompletedRevision = 0
      ClickRevision = 0
      InactivitySeconds = 0.
      InactivitySleepSeconds = 60. }

let private first observation =
    AvatarDirector.step observation AvatarDirector.initial |> fst

let private at time observation state =
    AvatarDirector.step { observation with NowSeconds = time } state

let private acting pose emotion gaze (output: DirectorOutput) =
    Expect.equal (output.Pose, output.Emotion, output.Gaze) (pose, emotion, gaze) "semantic acting channels"

let private directorTests =
    testList
        "director"
        [ testCase "semantic key parsers cover every slot emotion and overlay"
          <| fun () ->
              for slot in
                  [ PoseSlot.Natural
                    PoseSlot.Ponder
                    PoseSlot.Duty
                    PoseSlot.Proud
                    PoseSlot.Fluster
                    PoseSlot.Doze ] do
                  Expect.equal (PoseSlot.tryParse (PoseSlot.key slot)) (Some slot) "slot round trip"

              for emotion in
                  [ DirectorEmotion.Calm
                    DirectorEmotion.Cheerful
                    DirectorEmotion.Focused
                    DirectorEmotion.Thoughtful
                    DirectorEmotion.Curious
                    DirectorEmotion.Flustered
                    DirectorEmotion.Weary
                    DirectorEmotion.Sleepy ] do
                  Expect.equal
                      (DirectorEmotion.tryParse (DirectorEmotion.key emotion))
                      (Some emotion)
                      "emotion round trip"

              for emote in
                  [ EmoteOverlay.NoEmote
                    EmoteOverlay.Sweatdrop
                    EmoteOverlay.Sparkle
                    EmoteOverlay.SleepZzz ] do
                  Expect.equal (EmoteOverlay.tryParse (EmoteOverlay.key emote)) (Some emote) "overlay round trip"

              Expect.isNone (PoseSlot.tryParse "unknown") "strict slot"
              Expect.isNone (DirectorEmotion.tryParse "CALM") "canonical emotion"
              Expect.isNone (EmoteOverlay.tryParse "unknown") "strict overlay"
          testCase "thinking advances continuously and resets after interruption"
          <| fun () ->
              let thinking = { input with IsThinking = true }
              let early, s = AvatarDirector.step thinking AvatarDirector.initial
              acting PoseSlot.Ponder DirectorEmotion.Thoughtful DirectorGaze.Distant early
              Expect.isFalse early.DeepConcentration "early composed thinking"
              let deep, s = at 8. thinking s
              Expect.isTrue deep.DeepConcentration "8 seconds closes eyes"
              Expect.equal deep.Blink BlinkPhase.Closed "deep blink override"
              let edge, s = at 20. thinking s
              Expect.isTrue edge.DeepConcentration "20 is still deep concentration"
              let waiting, s = at 20.01 thinking s
              Expect.isTrue waiting.WaitingOnProvider "provider waiting"
              Expect.equal waiting.Emote EmoteOverlay.Sweatdrop "waiting cue"
              Expect.equal (AvatarDirector.toPmxDirective waiting).Expression Expression.Troubled "never blushing"
              let _, s = at 21. input s
              let reset, _ = at 22. thinking s
              Expect.isFalse reset.WaitingOnProvider "new thinking arc"
          testList
              "context"
              [ for pressure, pose, emotion, fatigue in
                    [ 0.2f, PoseSlot.Natural, DirectorEmotion.Calm, 0.f
                      0.55f, PoseSlot.Natural, DirectorEmotion.Focused, 0.f
                      0.70f, PoseSlot.Natural, DirectorEmotion.Focused, 0.225f
                      0.85f, PoseSlot.Natural, DirectorEmotion.Weary, 0.45f
                      0.92f, PoseSlot.Fluster, DirectorEmotion.Weary, 0.75f
                      1.f, PoseSlot.Fluster, DirectorEmotion.Weary, 1.f ] do
                    testCase (string pressure)
                    <| fun () ->
                        let output =
                            first
                                { input with
                                    ContextPressure = pressure }

                        acting pose emotion DirectorGaze.Viewer output
                        Expect.isLessThan (abs (output.ContextFatigue - fatigue)) 0.00001f "continuous fatigue"

                        if pose = PoseSlot.Fluster then
                            Expect.equal output.Emote EmoteOverlay.Sweatdrop "overload cue" ]
          testCase "fatigue is continuous across every pressure boundary"
          <| fun () ->
              let fatigue pressure =
                  first
                      { input with
                          ContextPressure = pressure }
                  |> _.ContextFatigue

              for boundary, expected in [ 0.55f, 0.f; 0.85f, 0.45f; 0.92f, 0.75f; 1.f, 1.f ] do
                  let below, exact, above =
                      fatigue (boundary - 0.000001f), fatigue boundary, fatigue (boundary + 0.000001f)

                  Expect.isLessThan (abs (exact - expected)) 0.00001f "boundary value"
                  Expect.isLessThan (abs (below - exact)) 0.00001f "continuous from below"
                  Expect.isLessThan (abs (above - exact)) 0.00001f "continuous from above"

          testCase "nonfinite pressure and clock readings preserve finite director state"
          <| fun () ->
              for pressure, expected in
                  [ Single.NaN, 0.f
                    Single.PositiveInfinity, 0.f
                    Single.NegativeInfinity, 0.f
                    -1.f, 0.f
                    2.f, 1.f ] do
                  let output =
                      first
                          { input with
                              ContextPressure = pressure
                              NowSeconds = Double.NaN }

                  let directive = AvatarDirector.toPmxDirective output
                  Expect.equal directive.Fatigue expected "sanitized pressure"
                  Expect.isTrue (Single.IsFinite directive.Fatigue) "finite PMX fatigue"
                  Expect.equal output.TransitionStartedAt 0. "invalid initial clock starts at zero"

              let tool = { input with IsRunningTool = true }
              let _, state = at 10. input AvatarDirector.initial
              let _, state = at 10.1 tool state

              for invalid in [ Double.NaN; Double.PositiveInfinity; Double.NegativeInfinity ] do
                  let held, heldState = at invalid tool state
                  Expect.equal held.Pose PoseSlot.Natural "invalid clock cannot commit pending intent"
                  let committed, _ = at 10.71 tool heldState
                  Expect.equal committed.Pose PoseSlot.Duty "valid clock resumes pending dwell"
                  Expect.isTrue (Double.IsFinite held.TransitionStartedAt) "finite transition clock"

          testCase "rewound clocks restart pending dwell and clear future timer anchors"
          <| fun () ->
              let tool = { input with IsRunningTool = true }
              let _, state = at 10. input AvatarDirector.initial
              let _, state = at 10.1 tool state
              let rewound, state = at 0. tool state
              Expect.equal rewound.Pose PoseSlot.Natural "rewind starts a new dwell"
              Expect.equal rewound.TransitionStartedAt 0. "transition anchor rebased"
              let before, state = at 0.59 tool state
              Expect.equal before.Pose PoseSlot.Natural "dwell still applies"
              let committed, _ = at 5. tool state
              Expect.equal committed.Pose PoseSlot.Duty "future old dwell does not stall work"

              let thinking = { input with IsThinking = true }
              let _, state = at 10.1 thinking AvatarDirector.initial
              let _, state = at 0. thinking state
              let deep, _ = at 8.1 thinking state
              Expect.isTrue deep.DeepConcentration "thinking clock restarts at rewind"

              let click = { input with ClickRevision = 1 }
              let _, state = at 10.1 click AvatarDirector.initial
              let _, state = at 0. click state
              let settled, _ = at 5. click state
              Expect.equal settled.Pose PoseSlot.Natural "old completion beat cannot remain in the future"

              let stream =
                  { input with
                      IsStreaming = true
                      StreamingChunkCount = 1 }

              let _, state = at 10.1 stream AvatarDirector.initial
              let quiet, state = at 0. stream state
              Expect.equal quiet.Lip LipStep.Closed "old chunk clock cleared"
              let fresh, _ = at 0.1 { stream with StreamingChunkCount = 2 } state
              Expect.equal fresh.Lip LipStep.Wide "new chunks articulate after rewind"

          testList
              "completion"
              [ for name, observation in
                    [ "duration",
                      { input with
                          CompletedTurnRevision = 1
                          LastTurnDurationSeconds = 3. }
                      "tools",
                      { input with
                          CompletedTurnRevision = 1
                          LastTurnToolCount = 2 }
                      "compact",
                      { input with
                          CompactCompletedRevision = 1 } ] do
                    testCase name
                    <| fun () ->
                        let proud, s = AvatarDirector.step observation AvatarDirector.initial
                        acting PoseSlot.Proud DirectorEmotion.Cheerful DirectorGaze.Viewer proud
                        Expect.equal proud.Emote EmoteOverlay.Sparkle "completion sparkle"

                        Expect.equal
                            (AvatarDirector.toPmxDirective proud).Action
                            (Some Galatea.Avatar.Action.Nod)
                            "completion nod"

                        let during, s = at 2.49 observation s
                        Expect.equal during.Pose PoseSlot.Proud "2.5 second beat"
                        let settled, _ = at 2.5 observation s
                        Expect.equal settled.Emotion DirectorEmotion.Calm "settles immediately after beat" ]
          testCase "trivial turns stay quiet and revision pulses are consumed"
          <| fun () ->
              let trivial =
                  { input with
                      CompletedTurnRevision = 1
                      LastTurnDurationSeconds = 2.99
                      LastTurnToolCount = 1 }

              let output, s = AvatarDirector.step trivial AvatarDirector.initial
              Expect.equal output.Emotion DirectorEmotion.Calm "trivial completion"
              let later, _ = at 3. trivial s
              Expect.equal later.Pose PoseSlot.Natural "no repeated pulse"
          testCase "click wakes sleeping character for exactly two seconds"
          <| fun () ->
              let asleep = { input with InactivitySeconds = 61. }
              let sleeping, s = AvatarDirector.step asleep AvatarDirector.initial
              Expect.equal sleeping.Pose PoseSlot.Doze "idle sleep"
              let click = { input with ClickRevision = 1 }
              let awake, s = at 1. click s
              acting PoseSlot.Proud DirectorEmotion.Cheerful DirectorGaze.Viewer awake
              Expect.equal awake.Emote EmoteOverlay.Sparkle "poke sparkle"
              Expect.equal (AvatarDirector.toPmxDirective awake).Action (Some Galatea.Avatar.Action.Wave) "poke wave"
              let settled, _ = at 3. click s
              Expect.equal settled.Pose PoseSlot.Natural "two second beat"
          testCase "unfocused window sleeps immediately and work prevents idle sleep"
          <| fun () ->
              let _, s =
                  AvatarDirector.step { input with IsRunningTool = true } AvatarDirector.initial

              let output, _ =
                  at
                      0.01
                      { input with
                          WindowFocused = false
                          HasError = true }
                      s

              acting PoseSlot.Doze DirectorEmotion.Sleepy DirectorGaze.Viewer output

              Expect.equal
                  (output.Paused, output.Blink, output.Emote)
                  (true, BlinkPhase.Closed, EmoteOverlay.SleepZzz)
                  "respect focus"

              Expect.equal (AvatarDirector.toPmxDirective output).Presence AvatarPresence.Sleeping "PMX sleep"

              for work in
                  [ { input with IsRunningTool = true }
                    { input with IsThinking = true }
                    { input with IsStreaming = true }
                    { input with HasQuestion = true }
                    { input with
                        HasDestructiveConfirm = true } ] do
                  Expect.notEqual
                      (first { work with InactivitySeconds = 100. }).Pose
                      PoseSlot.Doze
                      "working stays awake"
          testCase "600 ms candidate dwell rejects flicker and commits stable work"
          <| fun () ->
              let _, s = AvatarDirector.step input AvatarDirector.initial
              let tool, s = at 0.05 { input with IsRunningTool = true } s
              Expect.equal tool.Pose PoseSlot.Natural "50 ms tool burst"
              let thinking, s = at 0.1 { input with IsThinking = true } s
              Expect.equal thinking.Pose PoseSlot.Natural "50 ms reasoning burst"
              let _, s = at 0.15 input s
              let _, s = at 1. { input with IsRunningTool = true } s
              let before, s = at 1.59 { input with IsRunningTool = true } s
              Expect.equal before.Pose PoseSlot.Natural "not before dwell"
              let stable, _ = at 1.61 { input with IsRunningTool = true } s
              Expect.equal stable.Pose PoseSlot.Duty "stable candidate commits"
          testList
              "urgent"
              [ for name, observation, emotion in
                    [ "error", { input with HasError = true }, DirectorEmotion.Flustered
                      "disconnect", { input with Connected = false }, DirectorEmotion.Flustered
                      "confirm",
                      { input with
                          HasDestructiveConfirm = true },
                      DirectorEmotion.Flustered
                      "click", { input with ClickRevision = 1 }, DirectorEmotion.Cheerful
                      "question", { input with HasQuestion = true }, DirectorEmotion.Curious
                      "stream", { input with IsStreaming = true }, DirectorEmotion.Cheerful ] do
                    testCase name
                    <| fun () ->
                        let _, s = AvatarDirector.step input AvatarDirector.initial
                        let output, _ = at 0.05 observation s
                        Expect.equal output.Emotion emotion "urgent change bypasses dwell" ]
          testCase "gaze and PMX expression reflect observation semantics"
          <| fun () ->
              for observation, pose, emotion, gaze, vector in
                  [ { input with IsTypingComposer = true },
                    PoseSlot.Natural,
                    DirectorEmotion.Calm,
                    DirectorGaze.Composer,
                    Vector2(0.f, -0.22f)
                    { input with IsBrowsingPanel = true },
                    PoseSlot.Natural,
                    DirectorEmotion.Calm,
                    DirectorGaze.Workspace,
                    Vector2(0.22f, -0.06f)
                    { input with
                        IsExploringWebOrMcp = true },
                    PoseSlot.Duty,
                    DirectorEmotion.Curious,
                    DirectorGaze.Workspace,
                    Vector2(0.22f, -0.06f)
                    { input with HasSetupPrompt = true },
                    PoseSlot.Natural,
                    DirectorEmotion.Curious,
                    DirectorGaze.Viewer,
                    Vector2.Zero
                    { input with IsThinking = true },
                    PoseSlot.Ponder,
                    DirectorEmotion.Thoughtful,
                    DirectorGaze.Distant,
                    Vector2(-0.16f, 0.14f) ] do
                  let output = first observation
                  acting pose emotion gaze output
                  Expect.equal (AvatarDirector.toPmxDirective output).Gaze vector "PMX gaze"

              for observation in
                  [ { input with IsThinking = true }
                    { input with HasError = true }
                    { input with ContextPressure = 0.9f } ] do
                  Expect.equal
                      (first observation |> AvatarDirector.toPmxDirective).Expression
                      Expression.Troubled
                      "non-blushing troubled expression"
          testCase "asymmetric blink and every fourth double blink are deterministic"
          <| fun () ->
              for time, phase in
                  [ 3.79, BlinkPhase.Open
                    3.81, BlinkPhase.HalfClosed
                    3.86, BlinkPhase.Closed
                    3.97, BlinkPhase.HalfClosed
                    4.02, BlinkPhase.Open
                    12.86, BlinkPhase.HalfClosed
                    12.92, BlinkPhase.Closed
                    13.02, BlinkPhase.HalfClosed
                    4.5, BlinkPhase.Open ] do
                  Expect.equal (first { input with NowSeconds = time }).Blink phase "physical blink arc"
          testCase "lip sync only advances on chunks and rests after 350 ms"
          <| fun () ->
              let stream = { input with IsStreaming = true }
              let initial, s = AvatarDirector.step stream AvatarDirector.initial
              Expect.equal initial.Lip LipStep.Closed "no invented syllable"
              let one, s = at 0.1 { stream with StreamingChunkCount = 1 } s
              Expect.equal one.Lip LipStep.Small "first chunk"
              let unchanged, s = at 0.2 { stream with StreamingChunkCount = 1 } s
              Expect.equal unchanged.Lip LipStep.Small "clock does not advance mouth"
              let two, s = at 0.21 { stream with StreamingChunkCount = 2 } s
              Expect.equal two.Lip LipStep.Wide "second chunk"
              let three, s = at 0.22 { stream with StreamingChunkCount = 3 } s
              Expect.equal three.Lip LipStep.HappyOpen "third chunk"
              let four, s = at 0.23 { stream with StreamingChunkCount = 4 } s
              Expect.equal four.Lip LipStep.Closed "fourth chunk wraps"
              let _, s = at 0.24 { stream with StreamingChunkCount = 5 } s
              let rested, _ = at 0.60 { stream with StreamingChunkCount = 5 } s
              Expect.equal rested.Lip LipStep.Closed "chunk pause rests mouth"
          testCase "motion is pixel-only with no inter-pose blending"
          <| fun () ->
              let output = first input

              for curve, time, expected in
                  [ TransitionCurve.KineticBounce, 0.05, (0, -4)
                    TransitionCurve.KineticTremble, 0.05, (3, 0)
                    TransitionCurve.KineticSink, 0.18, (0, 4)
                    TransitionCurve.KineticSettle, 0.055, (0, 2) ] do
                  let output =
                      { output with
                          Transition = curve
                          TransitionStartedAt = 0.
                          PreviousFaceKey = Some "calm_open" }

                  for mode in
                      [ AvatarRenderMode.Graphics
                        AvatarRenderMode.Sixel
                        AvatarRenderMode.Full
                        AvatarRenderMode.Braille ] do
                      let motion = AvatarDirector.evaluateMotion time mode output

                      let expected =
                          if mode = AvatarRenderMode.Full || mode = AvatarRenderMode.Braille then
                              0, 0
                          else
                              expected

                      Expect.equal (motion.OffsetX, motion.OffsetY) expected "micro-motion by mode"
                      Expect.equal (motion.DissolveProgress, motion.PreviousFaceKey) (1.f, None) "no four-arm crossfade"

              let output =
                  { output with
                      Transition = TransitionCurve.FaceDissolve 0.12
                      PreviousFaceKey = Some "calm_open" }

              for mode in [ AvatarRenderMode.Full; AvatarRenderMode.Graphics ] do
                  let motion = AvatarDirector.evaluateMotion 0.06 mode output
                  Expect.floatClose Accuracy.medium (float motion.DissolveProgress) 0.5 "intra-pose half dissolve"

              let cut =
                  AvatarDirector.evaluateMotion
                      0.
                      AvatarRenderMode.Graphics
                      { output with
                          Transition = TransitionCurve.SnappyCut }

              Expect.equal cut.PreviousFaceKey None "snappy face cuts"
          testCase "calm face changes dissolve but lip and urgent faces cut"
          <| fun () ->
              let _, s = AvatarDirector.step input AvatarDirector.initial
              let pressure = { input with ContextPressure = 0.7f }
              let _, s = at 0.1 pressure s
              let focused, s = at 0.8 pressure s
              Expect.equal focused.Transition (TransitionCurve.FaceDissolve 0.12) "calm face shift"
              Expect.equal focused.PreviousFaceKey (Some "calm_open") "previous inner face only"
              let question, _ = at 0.81 { input with HasQuestion = true } s
              Expect.equal question.Transition TransitionCurve.SnappyCut "question face is crisp" ]

let private manifest =
    """{"schema_version":1,"id":"deepseek","display_name":"Whale","author":"Test Artist","license":"CC BY-NC-SA 4.0","license_file":"LICENSE.txt","model_match":["deepseek","whale"],"canvas":{"width":32,"height":48},"face_rect":{"x":8,"y":4,"width":16,"height":12,"rotation_deg":0},"poses":{"natural":"pose.png"},"faces":{"natural":{"calm_open":"green.png","weary_open":"blue.png","cheerful":"green.png"}},"overlays":{}}"""

let private writePng path width height color silhouette =
    use bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul)
    use canvas = new SKCanvas(bitmap)
    canvas.Clear SKColors.Transparent
    use paint = new SKPaint(Color = color)

    if silhouette then
        canvas.DrawRect(SKRect(4.f, 2.f, 28.f, 48.f), paint)
    else
        canvas.Clear color

    use image = SKImage.FromBitmap bitmap
    use data = image.Encode(SKEncodedImageFormat.Png, 100)
    File.WriteAllBytes(path, data.ToArray())

type private PackFixture() =
    let root = TestPaths.temporaryPath "m5-pack-"

    do
        Directory.CreateDirectory root |> ignore
        File.WriteAllText(Path.Combine(root, "pack.json"), manifest)
        File.WriteAllText(Path.Combine(root, "LICENSE.txt"), "Test Artist. CC BY-NC-SA 4.0.")
        writePng (Path.Combine(root, "pose.png")) 32 48 (SKColor(220uy, 160uy, 100uy)) true
        writePng (Path.Combine(root, "green.png")) 16 12 SKColors.Lime false
        writePng (Path.Combine(root, "blue.png")) 16 12 SKColors.Blue false

    member _.Root = root
    member _.Load() = CompanionPack.load root |> ok

    member _.Manifest(text: string) =
        File.WriteAllText(Path.Combine(root, "pack.json"), text)

    interface IDisposable with
        member _.Dispose() = Directory.Delete(root, true)

let private zipFiles (entries: (string * byte array * int option) list) =
    use memory = new MemoryStream()

    do
        use archive = new ZipArchive(memory, ZipArchiveMode.Create, true)

        for name, bytes, attributes in entries do
            let entry = archive.CreateEntry name
            attributes |> Option.iter (fun value -> entry.ExternalAttributes <- value)
            use target = entry.Open()
            target.Write(bytes, 0, bytes.Length)

    memory.ToArray()

let private packZip (fixture: PackFixture) prefix =
    Directory.GetFiles fixture.Root
    |> Array.map (fun file -> prefix + (Path.GetFileName file |> nonNull), File.ReadAllBytes file, None)
    |> Array.toList
    |> zipFiles

let private release (bytes: byte array) =
    { Id = "deepseek"
      Version = "1.0"
      ArchiveUri = Uri "https://example.invalid/pack.zip"
      Sha256 = Convert.ToHexString(SHA256.HashData bytes)
      License = "CC BY-NC-SA 4.0" }

let private packTests =
    testList
        "packs"
        [ testCase "options strict JSON round trip"
          <| fun () ->
              for mode in
                  [ CompanionMode.Auto
                    CompanionMode.Off
                    CompanionMode.Character "whale_2-girl" ] do
                  for display in
                      [ AvatarDisplay.Auto
                        AvatarDisplay.Chars
                        AvatarDisplay.Braille
                        AvatarDisplay.Kitty
                        AvatarDisplay.Sixel ] do
                      let options =
                          { CompanionOptions.defaults with
                              Mode = mode
                              Display = display
                              Emotes = false }

                      Expect.equal
                          (CompanionOptions.toJson options |> CompanionOptions.tryParse |> ok)
                          options
                          "preferences round trip"

              use empty = JsonDocument.Parse "{}"
              Expect.equal (CompanionOptions.tryParse empty.RootElement |> ok) CompanionOptions.defaults "defaults"
          testList
              "invalid preferences"
              [ for text in
                    [ "{\"extra\":true}"
                      "{\"mode\":\"../escape\"}"
                      "{\"mode\":\"A\"}"
                      "{\"display\":\"bad\"}"
                      "{\"emotes\":null}"
                      "{\"emotes\":false,\"emotes\":true}"
                      "[]" ] do
                    testCase text
                    <| fun () ->
                        use document = JsonDocument.Parse text
                        CompanionOptions.tryParse document.RootElement |> refused ]
          testCase "valid pack resolves absolute paths and attribution"
          <| fun () ->
              use fixture = new PackFixture()
              let pack = fixture.Load()
              Expect.equal pack.Id "deepseek" "id"
              Expect.equal pack.RootDirectory fixture.Root "root"
              Expect.isTrue (Path.IsPathFullyQualified pack.LicensePath) "resolved license"
              Expect.isTrue (File.Exists pack.Poses[PoseSlot.Natural]) "resolved natural"
          testList
              "invalid manifests"
              [ for name, before, after in
                    [ "schema", "\"schema_version\":1", "\"schema_version\":2"
                      "unknown", "\"schema_version\":1", "\"extra\":1,\"schema_version\":1"
                      "duplicate", "\"schema_version\":1", "\"schema_version\":1,\"schema_version\":1"
                      "traversal", "pose.png", "../pose.png"
                      "rooted", "pose.png", "/tmp/pose.png"
                      "backslash", "pose.png", "poses\\\\pose.png"
                      "no natural", "\"natural\":\"pose.png\"", "\"duty\":\"pose.png\""
                      "face bounds", "\"x\":8", "\"x\":30"
                      "canvas", "\"width\":32", "\"width\":0"
                      "unsafe id", "\"id\":\"deepseek\"", "\"id\":\"../bad\""
                      "unknown pose", "\"natural\":\"pose.png\"", "\"bad\":\"pose.png\""
                      "empty license", "\"license_file\":\"LICENSE.txt\"", "\"license_file\":\"\""
                      "unknown face property", "\"rotation_deg\":0", "\"rotation_deg\":0,\"extra\":0" ] do
                    testCase name
                    <| fun () ->
                        use fixture = new PackFixture()
                        fixture.Manifest(manifest.Replace(before, after, StringComparison.Ordinal))
                        CompanionPack.load fixture.Root |> refused ]
          testCase "missing empty oversized files and symbolic links are rejected"
          <| fun () ->
              use fixture = new PackFixture()
              let license = Path.Combine(fixture.Root, "LICENSE.txt")
              File.Delete license
              CompanionPack.load fixture.Root |> refused
              File.WriteAllText(license, "")
              CompanionPack.load fixture.Root |> refused
              File.WriteAllText(license, "license")
              let pose = Path.Combine(fixture.Root, "pose.png")
              File.Delete pose
              File.CreateSymbolicLink(pose, Path.Combine(fixture.Root, "green.png")) |> ignore
              CompanionPack.load fixture.Root |> refused
              File.Delete pose
              File.WriteAllBytes(pose, Array.zeroCreate (8 * 1024 * 1024 + 1))
              CompanionPack.load fixture.Root |> refused
              fixture.Manifest(String.replicate 65537 " ")
              CompanionPack.load fixture.Root |> refused
          testCase "relative directories and symbolic link roots are refused"
          <| fun () ->
              CompanionPack.load "relative" |> refused
              use fixture = new PackFixture()
              let link = fixture.Root + "-link"

              try
                  Directory.CreateSymbolicLink(link, fixture.Root) |> ignore
                  CompanionPack.load link |> refused
              finally
                  Directory.Delete link
          testCase "catalog discovers sorted valid packs reports broken packs and matches models"
          <| fun () ->
              use fixture = new PackFixture()
              let root = Path.Combine(fixture.Root, "catalog")
              Directory.CreateDirectory root |> ignore
              Expect.equal (CompanionCatalog.discover (Path.Combine(root, "missing"))) ([], []) "no installation"
              let pack = fixture.Load()

              let other =
                  { pack with
                      Id = "claude"
                      ModelMatch = [ "anthropic"; "claude" ] }

              let broken = Path.Combine(root, "broken")
              Directory.CreateDirectory broken |> ignore
              let bytes = packZip fixture ""

              let installed =
                  CompanionPackInstaller.installZipBytes root (release bytes) bytes |> ok

              let packs, errors = CompanionCatalog.discover root
              Expect.equal (List.map (fun (pack: CompanionPack) -> pack.Id) packs) [ "deepseek" ] "valid packs"
              Expect.equal errors.Length 1 "nonfatal broken folder"

              let choose mode model provider defaultId =
                  CompanionCatalog.resolve mode model provider defaultId [ other; installed ]
                  |> Option.map _.Id

              Expect.equal
                  (choose CompanionMode.Auto (Some "DEEPSEEK-v3") (Some "anthropic") None)
                  (Some "deepseek")
                  "model takes priority"

              Expect.equal (choose CompanionMode.Auto None (Some "Anthropic") None) (Some "claude") "provider match"
              Expect.equal (choose CompanionMode.Auto None None (Some "claude")) (Some "claude") "configured default"
              Expect.equal (choose CompanionMode.Auto None None None) (Some "deepseek") "deepseek fallback"

              Expect.equal
                  (choose (CompanionMode.Character "CLAUDE") None None None)
                  (Some "claude")
                  "explicit case insensitive"

              Expect.isNone (choose CompanionMode.Off None None None) "off"
              Expect.isNone (choose (CompanionMode.Character "absent") None None None) "missing explicit pack"

              Expect.equal
                  (CompanionCatalog.resolve CompanionMode.Auto None None None [ other ]
                   |> Option.map _.Id)
                  (Some "claude")
                  "first pack fallback"

              Expect.isNone (CompanionCatalog.resolve CompanionMode.Auto None None None []) "empty catalog"
          testList
              "zip layout"
              [ for prefix in [ ""; "deepseek/" ] do
                    testCase (if prefix = "" then "root" else "single folder")
                    <| fun () ->
                        use fixture = new PackFixture()
                        let bytes = packZip fixture prefix
                        let spec = release bytes
                        let root = Path.Combine(fixture.Root, "installed")
                        let pack = CompanionPackInstaller.installZipBytes root spec bytes |> ok
                        Expect.equal pack.RootDirectory (Path.Combine(root, "deepseek")) "published paths"
                        let replaced = CompanionPackInstaller.installZipBytes root spec bytes |> ok
                        Expect.isTrue (File.Exists replaced.LicensePath) "replacement remains valid"
                        Expect.equal (Directory.GetDirectories root |> Array.length) 1 "staging and backup removed" ]
          testCase "pinned digest is validated before attempting ZIP parsing"
          <| fun () ->
              let bytes = [| 1uy; 2uy |]

              let spec =
                  { release bytes with
                      Sha256 = String.replicate 64 "0" }

              match CompanionPackInstaller.installZipBytes "/unused" spec bytes with
              | Error error -> Expect.stringContains error "SHA-256 mismatch" "digest check precedes archive parser"
              | Ok _ -> failtest "invalid digest accepted"

              for digest in [ ""; String.replicate 64 "z"; String.replicate 63 "0" ] do
                  CompanionPackInstaller.verifySha256 digest bytes |> refused

              CompanionPackInstaller.verifySha256 ((release bytes).Sha256.ToLowerInvariant()) bytes
              |> ok
          testCase "corrupt ZIP metadata and compressed entries return errors and remove staging"
          <| fun () ->
              use fixture = new PackFixture()
              let compressed = zipFiles [ "pack.json", Encoding.UTF8.GetBytes manifest, None ]

              let dataOffset =
                  30
                  + int (BitConverter.ToUInt16(compressed, 26))
                  + int (BitConverter.ToUInt16(compressed, 28))

              compressed[dataOffset] <- 0x07uy

              use memory = new MemoryStream(compressed, false)
              use archive = new ZipArchive(memory, ZipArchiveMode.Read)
              use entry = archive.Entries[0].Open()

              Expect.throwsT<InvalidDataException>
                  (fun () -> entry.CopyTo Stream.Null)
                  "fixture has corrupt deflate data"

              for bytes in [ [| 1uy; 2uy; 3uy |]; compressed ] do
                  let root = Path.Combine(fixture.Root, "installed")
                  CompanionPackInstaller.installZipBytes root (release bytes) bytes |> refused
                  Expect.isEmpty (Directory.GetFileSystemEntries root) "corrupt archive staging removed"

          testList
              "truncated PNG updates"
              [ for asset in [ "pose.png"; "green.png"; "overlay.png" ] do
                    testCase asset
                    <| fun () ->
                        use fixture = new PackFixture()
                        writePng (Path.Combine(fixture.Root, "overlay.png")) 8 8 SKColors.White false

                        fixture.Manifest(
                            manifest.Replace(
                                "\"overlays\":{}",
                                "\"overlays\":{\"sparkle\":\"overlay.png\"}",
                                StringComparison.Ordinal
                            )
                        )

                        let root = Path.Combine(fixture.Root, "installed")
                        let bytes = packZip fixture ""

                        let installed =
                            CompanionPackInstaller.installZipBytes root (release bytes) bytes |> ok

                        File.WriteAllBytes(
                            Path.Combine(fixture.Root, asset),
                            [| 137uy; 80uy; 78uy; 71uy; 13uy; 10uy; 26uy; 10uy |]
                        )

                        CompanionPack.load fixture.Root |> refused
                        let invalid = packZip fixture ""
                        CompanionPackInstaller.installZipBytes root (release invalid) invalid |> refused
                        let retained = CompanionPack.load installed.RootDirectory |> ok
                        Expect.equal retained.AssetRevision installed.AssetRevision "working pack remains active"
                        Expect.equal (Directory.GetDirectories root |> Array.length) 1 "invalid staging removed" ]

          testCase "PNG decoding rejects incomplete streams and dimensions outside the asset limit"
          <| fun () ->
              use fixture = new PackFixture()
              let pose = Path.Combine(fixture.Root, "pose.png")
              let original = File.ReadAllBytes pose
              File.WriteAllBytes(pose, original[..40])
              CompanionPack.load fixture.Root |> refused

              for width, height in [ 4097, 1; 1, 4097 ] do
                  writePng pose width height SKColors.White false
                  CompanionPack.load fixture.Root |> refused

              writePng pose 4096 1 SKColors.White false
              fixture.Load() |> ignore

          testList
              "post-swap validation rollback"
              [ for nested in [ false; true ] do
                    testCase (if nested then "nested pack" else "root pack")
                    <| fun () ->
                        use fixture = new PackFixture()
                        let root = Path.Combine(fixture.Root, "installed")
                        let bytes = packZip fixture ""

                        let installed =
                            CompanionPackInstaller.installZipBytes root (release bytes) bytes |> ok

                        writePng (Path.Combine(fixture.Root, "pose.png")) 32 48 SKColors.Magenta true

                        for throws in [ false; true ] do
                            let staging = Path.Combine(root, ".stage-test")

                            let source =
                                if nested then
                                    Path.Combine(staging, "deepseek")
                                else
                                    staging

                            Directory.CreateDirectory source |> ignore

                            for file in Directory.GetFiles fixture.Root do
                                File.Copy(file, Path.Combine(source, Path.GetFileName file |> nonNull))

                            let validate destination =
                                Expect.equal destination installed.RootDirectory "validation uses final paths"
                                let backup = CompanionPack.load source |> ok

                                Expect.equal
                                    backup.AssetRevision
                                    installed.AssetRevision
                                    "backup intact until validation"

                                if throws then
                                    raise (IOException "post-swap read failed")
                                else
                                    File.WriteAllBytes(Path.Combine(destination, "pose.png"), [| 1uy |])
                                    CompanionPack.load destination

                            CompanionPackInstaller.publishValidated staging source installed.RootDirectory validate
                            |> refused

                            let restored = CompanionPack.load installed.RootDirectory |> ok
                            Expect.equal restored.AssetRevision installed.AssetRevision "previous pack restored"
                            Expect.isFalse (Directory.Exists staging) "failed new pack removed" ]

          testCase "validated install succeeds when the old backup cannot be removed"
          <| fun () ->
              use fixture = new PackFixture()
              let root = Path.Combine(fixture.Root, "installed")
              let bytes = packZip fixture ""

              let installed =
                  CompanionPackInstaller.installZipBytes root (release bytes) bytes |> ok

              let blocked = Path.Combine(installed.RootDirectory, "blocked")
              Directory.CreateDirectory blocked |> ignore
              let file = Path.Combine(blocked, "keep.txt")
              File.WriteAllText(file, "old backup")
              let permissions = File.GetUnixFileMode blocked

              try
                  File.SetUnixFileMode(blocked, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)

                  Expect.throwsT<UnauthorizedAccessException>
                      (fun () -> File.Delete file)
                      "fixture prevents backup deletion"

                  writePng (Path.Combine(fixture.Root, "pose.png")) 32 48 SKColors.Magenta true
                  let updated = packZip fixture ""

                  let active =
                      CompanionPackInstaller.installZipBytes root (release updated) updated |> ok

                  Expect.notEqual active.AssetRevision installed.AssetRevision "new artwork committed"

                  Expect.equal
                      (fixture.Load()).AssetRevision
                      active.AssetRevision
                      "reported success matches active pack"

                  Expect.isNonEmpty
                      (Directory.GetDirectories(root, ".stage-*"))
                      "unremovable backup retained for cleanup"
              finally
                  for directory in Directory.GetDirectories(root, "blocked", SearchOption.AllDirectories) do
                      File.SetUnixFileMode(directory, permissions)

          testList
              "unsafe archive"
              [ for name, attributes in
                    [ "../escape", None
                      "/absolute", None
                      "a\\b", None
                      "C:/drive", None
                      "link", Some(0xA000 <<< 16) ] do
                    testCase name
                    <| fun () ->
                        use fixture = new PackFixture()
                        let bytes = zipFiles [ name, [| 1uy |], attributes ]
                        let root = Path.Combine(fixture.Root, "installed")
                        CompanionPackInstaller.installZipBytes root (release bytes) bytes |> refused
                        Expect.isEmpty (Directory.GetFileSystemEntries root) "error removes staging" ]
          testCase "archive entry and inflation budgets are enforced"
          <| fun () ->
              use fixture = new PackFixture()

              for bytes in
                  [ zipFiles [ for i in 0..128 -> string i, [||], None ]
                    zipFiles [ "bomb", Array.zeroCreate (32 * 1024 * 1024 + 1), None ] ] do
                  CompanionPackInstaller.installZipBytes (Path.Combine(fixture.Root, "installed")) (release bytes) bytes
                  |> refused

              let huge = Array.zeroCreate<byte> (16 * 1024 * 1024 + 1)

              CompanionPackInstaller.installZipBytes fixture.Root (release huge) huge
              |> refused
          testCase "release ID mismatch leaves existing installation intact"
          <| fun () ->
              use fixture = new PackFixture()
              let bytes = packZip fixture ""
              let spec = { release bytes with Id = "claude" }

              CompanionPackInstaller.installZipBytes (Path.Combine(fixture.Root, "installed")) spec bytes
              |> refused

              Expect.isTrue (File.Exists(Path.Combine(fixture.Root, "pack.json"))) "source intact"
          testCaseAsync "download refuses HTTP and propagates offline errors"
          <| async {
              let mutable calls = 0

              let fetch _ (_: CancellationToken) =
                  calls <- calls + 1
                  Task.FromResult(Error "offline")

              let spec = release [||]

              let! insecure =
                  CompanionPackInstaller.installFromRelease
                      fetch
                      "/unused"
                      { spec with
                          ArchiveUri = Uri "http://example.invalid/pack.zip" }
                      CancellationToken.None
                  |> Async.AwaitTask

              refused insecure
              Expect.equal calls 0 "HTTP never fetched"

              let! offline =
                  CompanionPackInstaller.installFromRelease fetch "/unused" spec CancellationToken.None
                  |> Async.AwaitTask

              Expect.equal offline (Error "offline") "offline gracefully refused"
          } ]

let private morphModel =
    { Name = "synthetic"
      SourceSha256 = None
      Vertices = [||]
      Indices = [||]
      Textures = [||]
      Materials = [||]
      Bones = [| Bone.simple "両目" Vector3.Zero -1 |]
      Morphs = [| for name in [ "困る"; "照れ"; "なごみ"; "まばたき"; "にこり" ] -> Morph.vertex name [||] |]
      RigidBodies = [||]
      Joints = [||]
      Height = 1.f }

let private request state =
    { State = state
      Columns = 8
      Rows = 6
      CellPixelWidth = 4
      CellPixelHeight = 8
      Scrims = []
      Animating = true
      InputChangedAt = 0L }

let private pmxTests =
    testList
        "PMX"
        [ testCase "troubled never blushes even directly after shy"
          <| fun () ->
              let evaluator = Animator.Evaluator morphModel

              evaluator.Evaluate
                  { Scene.initial with
                      Expression = Expression.Shy }
              |> ignore

              let pose =
                  evaluator.Evaluate
                      { Scene.initial with
                          Time = 0.05
                          Expression = Expression.Troubled }

              Expect.isGreaterThan pose.MorphWeights[0] 0.f "troubled brow"
              Expect.equal pose.MorphWeights[1] 0.f "no lingering blush"
          testCase "fatigue progressively droops awake eyelids"
          <| fun () ->
              let lid fatigue =
                  (Animator.Evaluator morphModel).Evaluate { Scene.initial with Fatigue = fatigue }
                  |> _.MorphWeights
                  |> Array.item 3

              Expect.equal (lid 0.f) 0.f "fresh lids"
              Expect.isGreaterThan (lid 0.5f) (lid 0.f) "fatigue droop"
              Expect.isGreaterThan (lid 1.f) (lid 0.5f) "continuous fatigue"
          testCase "gaze and morph damping snaps first reset and discontinuous frames"
          <| fun () ->
              let evaluator = Animator.Evaluator morphModel

              let target =
                  { Scene.initial with
                      Expression = Expression.Troubled
                      Gaze = Vector2(1.f, 1.f) }

              let first = evaluator.Evaluate target
              Expect.equal first.MorphWeights[0] 0.65f "first frame exact"
              evaluator.Reset()
              evaluator.Evaluate Scene.initial |> ignore
              let damped = evaluator.Evaluate { target with Time = 0.2 }

              Expect.isLessThan
                  (abs (damped.MorphWeights[0] - 0.65f * (1.f - exp (-1.f))))
                  0.00001f
                  "200 ms morph damping"

              let dampedMatrix = damped.Matrices[0]

              let exactMatrix =
                  (Animator.Evaluator morphModel).Evaluate { target with Time = 0.2 }
                  |> _.Matrices
                  |> Array.head

              Expect.notEqual dampedMatrix exactMatrix "gaze damps before bone rotation"
              let jumped = evaluator.Evaluate { target with Time = 2. }
              Expect.equal jumped.MorphWeights[0] 0.65f "large jump snaps"
              let back = evaluator.Evaluate target
              Expect.equal back.MorphWeights[0] 0.65f "backward time snaps"
              evaluator.Reset()
              Expect.equal (evaluator.Evaluate target).MorphWeights[0] 0.65f "reset snaps"
          testList
              "repeated timestamps preserve damped morph and gaze"
              [ for secondary in [ false; true ] do
                    testCase (
                        if secondary then
                            "with secondary motion"
                        else
                            "primary only"
                    )
                    <| fun () ->
                        let model =
                            { morphModel with
                                Bones = [| morphModel.Bones[0]; Bone.simple "spring" Vector3.Zero 0 |] }

                        let profile: SecondaryMotion.Profile =
                            { Springs =
                                [| { Bone = 1
                                     Tip = Vector3.UnitY
                                     Stiffness = 4.f
                                     Damping = 3.f
                                     Gravity = Vector3(0.f, -2.f, 0.f)
                                     Radius = 0.04f
                                     MaxAngle = 0.6f } |]
                              Colliders = [||]
                              ExplicitJson = false }

                        let evaluator =
                            if secondary then
                                Animator.Evaluator(model, motion = profile)
                            else
                                Animator.Evaluator model

                        evaluator.Evaluate Scene.initial |> ignore

                        let target =
                            { Scene.initial with
                                Time = 0.1
                                Expression = Expression.Troubled
                                Gaze = Vector2.One }

                        let damped = evaluator.Evaluate target
                        let weight = damped.MorphWeights[0]
                        let gaze = damped.Matrices[0]
                        Expect.isGreaterThan weight 0.f "morph moves toward target"
                        Expect.isLessThan weight 0.65f "morph remains damped"
                        let repeated = evaluator.Evaluate target
                        Expect.equal repeated.MorphWeights[0] weight "zero time preserves exact morph weight"
                        Expect.equal repeated.Matrices[0] gaze "zero time preserves exact gaze"
                        let advanced = evaluator.Evaluate { target with Time = 0.2 }
                        Expect.isGreaterThan advanced.MorphWeights[0] weight "positive elapsed time resumes damping" ]

          testCase "worker adds four byte fatigue field and round trips troubled"
          <| fun () ->
              let state =
                  { Scene.initial with
                      Expression = Expression.Troubled
                      Fatigue = 0.73f }

              let bytes = WorkerProtocol.encodeRequest (request state)
              Expect.equal bytes.Length 102 "fixed header"
              let decoded, _, _, _, _, _ = WorkerProtocol.decodeRequest bytes
              Expect.equal decoded state "round trip"

              for invalid in [ -0.01f; 1.01f; Single.NaN; Single.PositiveInfinity ] do
                  Expect.throwsT<InvalidDataException>
                      (fun () ->
                          WorkerProtocol.encodeRequest (request { state with Fatigue = invalid })
                          |> ignore)
                      "reject invalid encode"

                  BitConverter.GetBytes(invalid).CopyTo(bytes, 98)

                  Expect.throwsT<InvalidDataException>
                      (fun () -> WorkerProtocol.decodeRequest bytes |> ignore)
                      "reject invalid decode"
          testCase "continuous fatigue may lead displayed frames while discrete intent must match"
          <| fun () ->
              let completed = request { Scene.initial with Fatigue = 0.5f }

              let current =
                  { completed with
                      State =
                          { completed.State with
                              Fatigue = 0.50001f } }

              Expect.isTrue (FrameAcceptance.accepts current completed) "continuous updates cannot starve completion"

              for state in
                  [ { current.State with
                        Expression = Expression.Troubled }
                    { current.State with
                        Action = Action.Wave }
                    { current.State with
                        Presence = AvatarPresence.Sleeping }
                    { current.State with
                        Mode = AvatarRenderMode.Braille }
                    { current.State with
                        Composition = Composition.Close } ] do
                  Expect.isFalse
                      (FrameAcceptance.accepts { current with State = state } completed)
                      "discrete intent mismatch" ]

let private renderRequest pack =
    { Pack = pack
      Pose = PoseSlot.Natural
      FaceKey = "calm_open"
      PreviousFaceKey = None
      DissolveProgress = 1.f
      Emote = EmoteOverlay.NoEmote
      EmotesEnabled = true
      OffsetX = 0
      OffsetY = 0
      Columns = 8
      Rows = 6
      CellPixelWidth = 4
      CellPixelHeight = 8
      Mode = AvatarRenderMode.Full
      BackdropColor = struct (18uy, 22uy, 31uy)
      Scrims = [] }

let private cellBuffer (image: TerminalFrame.Image) =
    let buffer = CellBuffer(image.Width, image.Height)

    let bounds =
        { X = 0
          Y = 0
          Width = image.Width
          Height = image.Height }

    image.Draw(Painter(buffer, bounds, bounds))
    buffer

let private pngBitmap (image: TerminalFrame.Image) =
    image.GraphicsPayload
    |> Option.defaultWith (fun () -> failtest "no graphics")
    |> Convert.FromBase64String
    |> SKBitmap.Decode

let private rendererTests =
    testList
        "renderer"
        [ testCase "narrow stage yields"
          <| fun () ->
              Expect.isFalse (CompanionRenderer.shouldRender 63 12) "narrow"
              Expect.isFalse (CompanionRenderer.shouldRender 64 11) "short"
              Expect.isTrue (CompanionRenderer.shouldRender 64 12) "minimum"
          testList
              "encoders"
              [ for mode in
                    [ AvatarRenderMode.Graphics
                      AvatarRenderMode.Sixel
                      AvatarRenderMode.Full
                      AvatarRenderMode.Braille ] do
                    testCase (string mode)
                    <| fun () ->
                        use fixture = new PackFixture()
                        use renderer = new CompanionRenderer()

                        let image =
                            renderer.Render
                                { renderRequest (fixture.Load()) with
                                    Mode = mode }

                        Expect.equal (image.Width, image.Height) (8, 6) "cell dimensions"
                        let struct (material, height) = image.Hit(3, 3)
                        Expect.equal material 0 "character click material"
                        Expect.isGreaterThan height 0.f "click height"

                        Expect.equal
                            (let struct (m, _) = image.Hit(0, 0) in m)
                            -1
                            "transparent background not clickable"

                        match mode with
                        | AvatarRenderMode.Graphics ->
                            Expect.equal image.GraphicsFormat GraphicsFormat.KittyPng "Kitty encoding"
                            let bytes = image.GraphicsPayload |> Option.get |> Convert.FromBase64String

                            Expect.sequenceEqual
                                bytes[0..7]
                                [| 137uy; 80uy; 78uy; 71uy; 13uy; 10uy; 26uy; 10uy |]
                                "PNG signature"

                            use decoded = pngBitmap image
                            Expect.equal (decoded.Width, decoded.Height) (32, 48) "valid PNG"
                        | AvatarRenderMode.Sixel ->
                            let payload = image.GraphicsPayload |> Option.get

                            Expect.isTrue
                                (payload.StartsWith("\u001bP0;1;0q", StringComparison.Ordinal))
                                "Sixel DCS prefix"

                            Expect.isTrue (payload.EndsWith("\u001b\\", StringComparison.Ordinal)) "Sixel ST"
                            Expect.equal image.GraphicsFormat GraphicsFormat.SixelDcs "Sixel encoding"
                        | AvatarRenderMode.Full ->
                            let cells = cellBuffer image
                            Expect.equal cells[3, 3].Text "▀" "opaque character uses truecolor half block"
                            Expect.equal cells[0, 0].Text " " "fully transparent margin uses ASCII space"

                            Expect.equal
                                cells[0, 0].Style.Foreground
                                (Rgb(18uy, 22uy, 31uy))
                                "transparent foreground is backdrop"

                            Expect.equal
                                cells[0, 0].Style.Background
                                (Rgb(18uy, 22uy, 31uy))
                                "transparent background is backdrop"
                        | AvatarRenderMode.Braille ->
                            let cells = cellBuffer image
                            let code = Char.ConvertToUtf32(cells[3, 3].Text, 0)
                            Expect.isTrue (code > 0x2800 && code <= 0x28ff) "visible Braille dots" ]
          testCase "asset revisions refresh both bitmap and frame caches at the same paths"
          <| fun () ->
              use fixture = new PackFixture()
              use renderer = new CompanionRenderer()
              let original = fixture.Load()
              Expect.equal (fixture.Load()).AssetRevision original.AssetRevision "revision is deterministic"

              let req =
                  { renderRequest original with
                      Mode = AvatarRenderMode.Graphics
                      FaceKey = "missing" }

              let first = renderer.Render req

              let pixel image =
                  use bitmap = pngBitmap image
                  bitmap.GetPixel(16, 30)

              Expect.equal (pixel first) (SKColor(220uy, 160uy, 100uy)) "original artwork"
              writePng original.Poses[PoseSlot.Natural] 32 48 SKColors.Magenta true
              let updated = fixture.Load()
              Expect.notEqual updated.AssetRevision original.AssetRevision "content changes revision"
              let next = renderer.Render { req with Pack = updated }
              Expect.equal (pixel next) SKColors.Magenta "retained renderer decodes new artwork"
              Expect.equal renderer.CacheMisses 2L "new revision misses frame cache"
              Expect.equal (pixel first) (SKColor(220uy, 160uy, 100uy)) "published old frame stays immutable"

              Expect.isTrue
                  (obj.ReferenceEquals(next, renderer.Render { req with Pack = fixture.Load() }))
                  "same revision stays cached"

          testList
              "Braille contrast"
              [ for name, color, backdrop in
                    [ "light on dark", SKColors.White, struct (0uy, 0uy, 0uy)
                      "dark on light", SKColors.Black, struct (255uy, 255uy, 255uy) ] do
                    testCase name
                    <| fun () ->
                        use fixture = new PackFixture()
                        writePng (Path.Combine(fixture.Root, "pose.png")) 32 48 color true
                        use renderer = new CompanionRenderer()

                        let image =
                            renderer.Render
                                { renderRequest (fixture.Load()) with
                                    Mode = AvatarRenderMode.Braille
                                    FaceKey = "missing"
                                    BackdropColor = backdrop }

                        let cells = cellBuffer image

                        let visible =
                            [ for y in 0 .. image.Height - 1 do
                                  for x in 0 .. image.Width - 1 do
                                      if Char.ConvertToUtf32(cells[x, y].Text, 0) > 0x2800 then
                                          yield cells[x, y] ]

                        Expect.isNonEmpty visible "contrasting sprite has visible dots"
                        Expect.equal cells[3, 3].Text "⣿" "opaque interior lights every dot"

                        Expect.equal
                            cells[3, 3].Style.Foreground
                            (Rgb(color.Red, color.Green, color.Blue))
                            "lit samples set foreground"

                        Expect.equal
                            (let struct (material, _) = image.Hit(3, 3) in material)
                            0
                            "visible sprite is clickable" ]

          testCase "Kitty caps uniformly while Sixel uses terminal pixels for artwork scrims and hits"
          <| fun () ->
              use fixture = new PackFixture()
              use renderer = new CompanionRenderer()

              let req =
                  { renderRequest (fixture.Load()) with
                      Columns = 160
                      Rows = 60
                      CellPixelWidth = 16
                      CellPixelHeight = 32
                      FaceKey = "missing"
                      Mode = AvatarRenderMode.Graphics }

              use kitty = renderer.Render req |> pngBitmap
              Expect.equal (kitty.Width, kitty.Height) (2048, 1536) "Kitty preserves exact 4:3 aspect"

              let sixel =
                  renderer.Render
                      { req with
                          Mode = AvatarRenderMode.Sixel }

              Expect.stringContains
                  (sixel.GraphicsPayload |> Option.get)
                  "\"1;1;2560;1920"
                  "Sixel retains exact cell pixels"

              let material col row =
                  let struct (value, _) = sixel.Hit(col, row) in value

              Expect.equal (material 80 40) 0 "visible center hit"
              Expect.equal (material 45 40) -1 "left transparent cell misses"
              Expect.equal (material 51 40) 0 "left sprite cells hit"
              Expect.equal (material 108 40) 0 "right sprite cells hit"
              Expect.equal (material 115 40) -1 "right transparent cell misses"
              let cells = cellBuffer sixel
              Expect.equal cells[80, 40].Style.Foreground (Rgb(220uy, 160uy, 100uy)) "cell samples match raster"

              let scrim =
                  { Column = 80
                    Row = 40
                    Columns = 1
                    Rows = 1
                    Tint = struct (0uy, 0uy, 0uy)
                    Amount = 1. }

              let shaded =
                  renderer.Render
                      { req with
                          Mode = AvatarRenderMode.Sixel
                          Scrims = [ scrim ] }
                  |> cellBuffer

              Expect.equal shaded[80, 40].Style.Foreground (Rgb(0uy, 0uy, 0uy)) "scrim uses terminal cell pixels"
              Expect.equal shaded[79, 40].Style.Foreground cells[79, 40].Style.Foreground "neighbor remains unchanged"

          testCase "Sixel pixel budget keeps hits within the actual raster footprint"
          <| fun () ->
              use fixture = new PackFixture()
              use renderer = new CompanionRenderer()

              let req =
                  { renderRequest (fixture.Load()) with
                      Columns = 32
                      Rows = 32
                      CellPixelWidth = 128
                      CellPixelHeight = 128
                      Mode = AvatarRenderMode.Sixel
                      FaceKey = "missing" }

              let image = renderer.Render req
              Expect.stringContains (image.GraphicsPayload |> Option.get) "\"1;1;2896;2896" "uniform budget scale"

              let material col row =
                  let struct (value, _) = image.Hit(col, row) in value

              Expect.equal (material 11 21) 0 "artwork inside actual pixel footprint hits"
              Expect.equal (material 16 30) -1 "cells below capped raster miss"
              Expect.equal (material 30 16) -1 "cells right of capped raster miss"
          testCase "face dissolve endpoints and intermediate remain distinct while body stays locked"
          <| fun () ->
              use fixture = new PackFixture()
              use renderer = new CompanionRenderer()

              let req =
                  { renderRequest (fixture.Load()) with
                      Mode = AvatarRenderMode.Graphics
                      FaceKey = "weary_open"
                      PreviousFaceKey = Some "calm_open" }

              let start = renderer.Render { req with DissolveProgress = 0.f }
              let middle = renderer.Render { req with DissolveProgress = 0.5f }
              let finish = renderer.Render { req with DissolveProgress = 1.f }
              Expect.notEqual middle.GraphicsPayload start.GraphicsPayload "distinct intermediate"
              Expect.notEqual middle.GraphicsPayload finish.GraphicsPayload "distinct endpoint"
              use a = pngBitmap start
              use b = pngBitmap middle
              Expect.equal (a.GetPixel(16, 30)) (b.GetPixel(16, 30)) "body pixels locked"
          testCase "missing poses and face suffixes fall back gracefully"
          <| fun () ->
              use fixture = new PackFixture()
              use renderer = new CompanionRenderer()
              let req = renderRequest (fixture.Load())
              let natural = renderer.Render req
              let fallback = renderer.Render { req with Pose = PoseSlot.Duty }
              Expect.isTrue (obj.ReferenceEquals(natural, fallback)) "resolved pose cache key"

              renderer.Render
                  { req with
                      FaceKey = "cheerful_lip_small" }
              |> ignore

              renderer.Render { req with FaceKey = "unknown_open" } |> ignore
          testCase "scrims tint cell output and graphics consistently"
          <| fun () ->
              use fixture = new PackFixture()
              use renderer = new CompanionRenderer()

              let req =
                  { renderRequest (fixture.Load()) with
                      Mode = AvatarRenderMode.Graphics }

              let scrim =
                  { Column = 2
                    Row = 2
                    Columns = 4
                    Rows = 3
                    Tint = struct (0uy, 0uy, 0uy)
                    Amount = 0.75 }

              use before = renderer.Render req |> pngBitmap
              use after = renderer.Render { req with Scrims = [ scrim ] } |> pngBitmap
              Expect.isLessThan (after.GetPixel(16, 30).Red) (before.GetPixel(16, 30).Red) "graphics darkened"

              let color (image: TerminalFrame.Image) =
                  match image.Background(3, 3) with
                  | Rgb(r, _, _) -> r
                  | _ -> failtest "truecolor expected"

              Expect.isLessThan
                  (renderer.Render { req with Scrims = [ scrim ] } |> color)
                  (renderer.Render req |> color)
                  "fallback darkened"
          testCase "LRU quantizes dissolve retains hot frames and disposes cleanly"
          <| fun () ->
              use fixture = new PackFixture()
              let renderer = new CompanionRenderer(maxCachedFrames = 2)
              let req = renderRequest (fixture.Load())
              let a = renderer.Render req

              let b =
                  { req with
                      FaceKey = "weary_open"
                      PreviousFaceKey = Some "calm_open"
                      DissolveProgress = 0.30f }

              let first = renderer.Render b
              let quantized = renderer.Render { b with DissolveProgress = 0.34f }
              Expect.isTrue (obj.ReferenceEquals(first, quantized)) "four dissolve cache steps"
              renderer.Render req |> ignore
              renderer.Render { req with FaceKey = "missing" } |> ignore
              Expect.equal renderer.CachedCount 2 "bounded cache"
              Expect.isTrue (obj.ReferenceEquals(a, renderer.Render req)) "recent entry retained"
              Expect.equal renderer.CacheHits 3L "cache hits"
              renderer.Render b |> ignore
              Expect.equal renderer.CacheMisses 4L "eviction causes miss"
              (renderer :> IDisposable).Dispose()
              (renderer :> IDisposable).Dispose()
              Expect.equal renderer.CachedCount 0 "dispose clears frames"

              Expect.throwsT<ObjectDisposedException>
                  (fun () -> renderer.Render req |> ignore)
                  "disposed owner refuses render"

              Expect.throwsT<ArgumentException>
                  (fun () -> new CompanionRenderer(maxCachedFrames = 0) |> ignore)
                  "capacity must be positive"
          testCase "cell modes ignore pixel movement and graphics preserve alpha"
          <| fun () ->
              use fixture = new PackFixture()
              use renderer = new CompanionRenderer()
              let req = renderRequest (fixture.Load())

              for mode in [ AvatarRenderMode.Full; AvatarRenderMode.Braille ] do
                  let a = renderer.Render { req with Mode = mode }

                  let b =
                      renderer.Render
                          { req with
                              Mode = mode
                              OffsetX = 4
                              OffsetY = 4 }

                  Expect.isTrue (obj.ReferenceEquals(a, b)) "cell modes never jump rows"

              use image =
                  renderer.Render
                      { req with
                          Mode = AvatarRenderMode.Graphics }
                  |> pngBitmap

              Expect.equal (image.GetPixel(0, 0).Alpha) 0uy "Kitty background stays transparent"
          testCase "procedural emotes and supplied overlay toggle"
          <| fun () ->
              use fixture = new PackFixture()
              use renderer = new CompanionRenderer()

              let req =
                  { renderRequest (fixture.Load()) with
                      Mode = AvatarRenderMode.Graphics }

              let plain = renderer.Render req

              for emote in [ EmoteOverlay.Sweatdrop; EmoteOverlay.Sparkle; EmoteOverlay.SleepZzz ] do
                  let decorated = renderer.Render { req with Emote = emote }
                  Expect.notEqual decorated.GraphicsPayload plain.GraphicsPayload "visible cue"

                  let hidden =
                      renderer.Render
                          { req with
                              Emote = emote
                              EmotesEnabled = false }

                  Expect.equal hidden.GraphicsPayload plain.GraphicsPayload "emotes off"

              let pack =
                  { req.Pack with
                      Overlays = Map.ofList [ EmoteOverlay.Sparkle, Path.Combine(fixture.Root, "green.png") ] }

              Expect.notEqual
                  (renderer.Render
                      { req with
                          Pack = pack
                          Emote = EmoteOverlay.Sparkle })
                      .GraphicsPayload
                  plain.GraphicsPayload
                  "pack overlay" ]

let private edgeTests =
    testList
        "edges"
        [ testCase "scrim over transparent background never creates a poke target"
          <| fun () ->
              use fixture = new PackFixture()
              use renderer = new CompanionRenderer()
              let req = renderRequest (fixture.Load())

              let scrim =
                  { Column = 0
                    Row = 0
                    Columns = 8
                    Rows = 6
                    Tint = struct (0uy, 0uy, 0uy)
                    Amount = 1. }

              let image = renderer.Render { req with Scrims = [ scrim ] }
              let struct (material, _) = image.Hit(0, 0)
              Expect.equal material -1 "only character pixels are clickable"
          testCase "transparent face dissolve preserves coverage"
          <| fun () ->
              use fixture = new PackFixture()
              writePng (Path.Combine(fixture.Root, "green.png")) 16 12 (SKColor(0uy, 255uy, 0uy, 128uy)) false
              writePng (Path.Combine(fixture.Root, "blue.png")) 16 12 (SKColor(0uy, 0uy, 255uy, 128uy)) false
              use renderer = new CompanionRenderer()

              let req =
                  { renderRequest (fixture.Load()) with
                      Mode = AvatarRenderMode.Graphics
                      FaceKey = "weary_open"
                      PreviousFaceKey = Some "calm_open" }

              use middle = renderer.Render { req with DissolveProgress = 0.34f } |> pngBitmap
              let color = middle.GetPixel(16, 10)

              Expect.isTrue
                  (color.Green > 50uy && color.Blue > 40uy && color.Red > 90uy)
                  "weighted translucent patches preserve underlying base"
          testCase "half block averages and RGB ordering match top and bottom samples"
          <| fun () ->
              use fixture = new PackFixture()
              use bitmap = new SKBitmap(32, 48)
              use canvas = new SKCanvas(bitmap)
              canvas.Clear SKColors.Red
              use paint = new SKPaint(Color = SKColors.Blue)
              canvas.DrawRect(SKRect(0.f, 4.f, 32.f, 8.f), paint)
              use image = SKImage.FromBitmap bitmap
              use data = image.Encode(SKEncodedImageFormat.Png, 100)
              File.WriteAllBytes(Path.Combine(fixture.Root, "pose.png"), data.ToArray())
              use renderer = new CompanionRenderer()

              let cells =
                  renderer.Render
                      { renderRequest (fixture.Load()) with
                          FaceKey = "missing" }
                  |> cellBuffer

              Expect.equal cells[0, 0].Style.Foreground (Rgb(255uy, 0uy, 0uy)) "upper half foreground"
              Expect.equal cells[0, 0].Style.Background (Rgb(0uy, 0uy, 255uy)) "lower half background"
          testCase "renderer caps pixels and rejects corrupt assets and invalid scrims"
          <| fun () ->
              use fixture = new PackFixture()
              let pack = fixture.Load()
              use renderer = new CompanionRenderer()

              let req =
                  { renderRequest pack with
                      Mode = AvatarRenderMode.Graphics
                      Columns = 17
                      CellPixelWidth = 128 }

              use image = renderer.Render req |> pngBitmap
              Expect.equal image.Width 2048 "maximum pixel width"

              Expect.throwsT<ArgumentException>
                  (fun () ->
                      renderer.Render
                          { req with
                              DissolveProgress = Single.NaN }
                      |> ignore)
                  "nonfinite dissolve"

              let invalid =
                  { Column = 0
                    Row = 0
                    Columns = 1
                    Rows = 1
                    Tint = struct (0uy, 0uy, 0uy)
                    Amount = Double.NaN }

              Expect.throwsT<ArgumentException>
                  (fun () -> renderer.Render { req with Scrims = [ invalid ] } |> ignore)
                  "nonfinite scrim"

              File.WriteAllBytes(Path.Combine(fixture.Root, "pose.png"), [| 1uy |])
              use fresh = new CompanionRenderer()

              Expect.throwsT<InvalidDataException>
                  (fun () -> fresh.Render(renderRequest pack) |> ignore)
                  "corrupt image refusal"
          testCase "inactivity click wakes without requiring upstream idle reset"
          <| fun () ->
              let asleep = { input with InactivitySeconds = 100. }
              let _, state = AvatarDirector.step asleep AvatarDirector.initial
              let awake, _ = at 1. { asleep with ClickRevision = 1 } state
              Expect.equal awake.Pose PoseSlot.Proud "click takes priority over inactivity"
          testCase "chunk counter jumps consume all received chunks without clock driven steps"
          <| fun () ->
              let stream = { input with IsStreaming = true }
              let _, state = AvatarDirector.step stream AvatarDirector.initial
              let output, _ = at 0.1 { stream with StreamingChunkCount = 3 } state
              Expect.equal output.Lip LipStep.HappyOpen "three coalesced chunks"
          testCase "bad update preserves installed pack and removes staging"
          <| fun () ->
              use fixture = new PackFixture()
              let root = Path.Combine(fixture.Root, "installed")
              let bytes = packZip fixture ""

              let installed =
                  CompanionPackInstaller.installZipBytes root (release bytes) bytes |> ok

              let original = File.ReadAllBytes installed.Poses[PoseSlot.Natural]
              fixture.Manifest(manifest.Replace("\"id\":\"deepseek\"", "\"id\":\"claude\"", StringComparison.Ordinal))
              let invalid = packZip fixture ""
              CompanionPackInstaller.installZipBytes root (release invalid) invalid |> refused

              Expect.sequenceEqual
                  (File.ReadAllBytes installed.Poses[PoseSlot.Natural])
                  original
                  "original installation retained"

              Expect.equal (Directory.GetDirectories root |> Array.length) 1 "no staging remnants"
          testCaseAsync "HTTPS fetch installs verified bytes and forwards cancellation token"
          <| async {
              use fixture = new PackFixture()
              use cancellation = new CancellationTokenSource()
              let bytes = packZip fixture ""
              let spec = release bytes

              let fetch uri token =
                  Expect.equal uri spec.ArchiveUri "pinned release URI"
                  Expect.equal token cancellation.Token "caller owns cancellation"
                  Task.FromResult(Ok bytes)

              let! installed =
                  CompanionPackInstaller.installFromRelease
                      fetch
                      (Path.Combine(fixture.Root, "installed"))
                      spec
                      cancellation.Token
                  |> Async.AwaitTask

              Expect.equal (ok installed).Id "deepseek" "download installed"
          } ]

let private interruptionTests =
    testList
        "interruptions"
        [ testCase "installer refuses malformed root paths as an expected error"
          <| fun () ->
              let bytes = [| 1uy |]

              CompanionPackInstaller.installZipBytes "/tmp/\u0000" (release bytes) bytes
              |> refused
          testCase "every click restarts bounce even while already proud"
          <| fun () ->
              let click = { input with ClickRevision = 1 }
              let _, state = AvatarDirector.step click AvatarDirector.initial
              let again, _ = at 1. { click with ClickRevision = 2 } state
              Expect.equal again.Transition TransitionCurve.KineticBounce "poke bounce retriggers"
              Expect.equal again.TransitionStartedAt 1. "new beat clock"
          testCase "higher priority prompts stop stream lip sync immediately"
          <| fun () ->
              let stream =
                  { input with
                      IsStreaming = true
                      StreamingChunkCount = 1 }

              let _, state = AvatarDirector.step stream AvatarDirector.initial

              for urgent in
                  [ { stream with HasError = true }
                    { stream with HasQuestion = true }
                    { stream with ClickRevision = 1 } ] do
                  let output, next = at 0.1 urgent state
                  Expect.equal output.Lip LipStep.Closed "interrupt closes mouth"
                  Expect.isFalse (AvatarDirector.toPmxDirective output).Speaking "PMX speaking muted"
                  let resumed, _ = at 0.2 stream next

                  if not urgent.HasError && not urgent.HasQuestion then
                      Expect.equal resumed.Pose PoseSlot.Proud "click beat stays in charge"
                  else
                      Expect.equal resumed.Emotion DirectorEmotion.Cheerful "stream resumes urgently"
          testCase "blink changes cannot truncate inter-pose motion"
          <| fun () ->
              let _, state =
                  AvatarDirector.step { input with NowSeconds = 3.79 } AvatarDirector.initial

              let error = { input with HasError = true }
              let startled, state = at 3.80 error state
              Expect.equal startled.Transition TransitionCurve.KineticTremble "pose change starts tremble"
              let blinking, _ = at 3.86 error state
              Expect.equal blinking.Blink BlinkPhase.Closed "eyelids still articulate"
              Expect.equal blinking.Transition TransitionCurve.KineticTremble "full motion retained"
              Expect.equal blinking.TransitionStartedAt 3.80 "motion start retained" ]

[<Tests>]
let tests =
    testList
        "milestone five avatar"
        [ testList
              "unit"
              [ directorTests
                packTests
                pmxTests
                rendererTests
                edgeTests
                interruptionTests ] ]
