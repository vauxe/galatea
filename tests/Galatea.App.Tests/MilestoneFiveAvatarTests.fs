module Galatea.App.MilestoneFiveAvatarTests

open System
open System.Buffers.Binary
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
      CacheAgeSeconds = None
      CacheWarnSeconds = 240.
      InactivitySleepSeconds = 300. }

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
              Expect.equal waiting.Emote EmoteOverlay.Sweatdrop "waiting cue"
              Expect.equal (AvatarDirector.toPmxDirective waiting).Expression Expression.Troubled "never blushing"
              let _, s = at 21. input s
              let reset, _ = at 22. thinking s
              Expect.isFalse reset.DeepConcentration "new thinking arc"
              Expect.equal reset.Emote EmoteOverlay.NoEmote "waiting cue resets"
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
              let asleep = { input with InactivitySeconds = 300. }
              let sleeping, s = AvatarDirector.step asleep AvatarDirector.initial
              Expect.equal sleeping.Pose PoseSlot.Doze "idle sleep"
              let click = { input with ClickRevision = 1 }
              let awake, s = at 1. click s
              acting PoseSlot.Proud DirectorEmotion.Cheerful DirectorGaze.Viewer awake
              Expect.equal awake.Emote EmoteOverlay.Sparkle "poke sparkle"
              Expect.equal (AvatarDirector.toPmxDirective awake).Action (Some Galatea.Avatar.Action.Wave) "poke wave"
              let settled, _ = at 3. click s
              Expect.equal settled.Pose PoseSlot.Natural "two second beat"
          testCase "idle sleep starts at five minutes and completion alone cannot wake"
          <| fun () ->
              let early =
                  { input with
                      NowSeconds = 299.75
                      InactivitySeconds = 299.75 }

              let awake, state = AvatarDirector.step early AvatarDirector.initial
              Expect.equal awake.Pose PoseSlot.Natural "still awake"
              Expect.equal (AvatarDirector.nextWakeup early state) (Some 300.) "exact idle deadline"

              let asleep = { early with InactivitySeconds = 300. }
              let sleeping, state = at 300. asleep state
              acting PoseSlot.Doze DirectorEmotion.Sleepy DirectorGaze.Viewer sleeping
              Expect.equal (sleeping.Blink, sleeping.Emote) (BlinkPhase.Closed, EmoteOverlay.SleepZzz) "sleep face"

              let completed, state =
                  at
                      301.
                      { asleep with
                          CompactCompletedRevision = 1 }
                      state

              Expect.equal (completed.Pose, completed.Action) (PoseSlot.Doze, None) "completion keeps sleep"

              let working, _ = at 302. { asleep with IsThinking = true } state
              Expect.equal working.Pose PoseSlot.Ponder "model work wakes immediately"
          testCase "only in-app activity holds off idle sleep"
          <| fun () ->
              for work in
                  [ { input with IsRunningTool = true }
                    { input with IsThinking = true }
                    { input with IsStreaming = true }
                    { input with HasQuestion = true }
                    { input with HasSetupPrompt = true }
                    { input with HasError = true }
                    { input with
                        HasDestructiveConfirm = true }
                    { input with IsTypingComposer = true }
                    { input with IsBrowsingPanel = true } ] do
                  let idle = { work with InactivitySeconds = 300. }
                  let output, state = AvatarDirector.step idle AvatarDirector.initial
                  Expect.notEqual output.Pose PoseSlot.Doze "in-app activity stays awake"
                  let beforeDeadline = { idle with InactivitySeconds = 299. }

                  Expect.isTrue
                      (AvatarDirector.nextWakeup beforeDeadline state |> Option.forall ((<) 1.))
                      "no idle deadline while active"
          testCase "cache cue starts and ends at the exact age while browsing or typing"
          <| fun () ->
              let early =
                  { input with
                      NowSeconds = 239.75
                      CacheAgeSeconds = Some 239.75 }

              let output, state = AvatarDirector.step early AvatarDirector.initial
              Expect.equal output.Emotion DirectorEmotion.Calm "before the cache deadline"
              Expect.equal (AvatarDirector.nextWakeup early state) (Some 240.) "exact warning deadline"

              let warn =
                  { input with
                      NowSeconds = 240.
                      CacheAgeSeconds = Some 240. }

              for observation, gaze in
                  [ warn, DirectorGaze.Viewer
                    { warn with IsTypingComposer = true }, DirectorGaze.Composer
                    { warn with IsBrowsingPanel = true }, DirectorGaze.Workspace ] do
                  let output, state = AvatarDirector.step observation state
                  acting PoseSlot.Natural DirectorEmotion.Sleepy gaze output
                  Expect.equal output.Emote EmoteOverlay.Sweatdrop "silent ambient cue"
                  Expect.equal (AvatarDirector.nextWakeup observation state) (Some 300.) "exact expiry deadline"
                  let directive = AvatarDirector.toPmxDirective output
                  Expect.equal directive.Fatigue 0.65f "PMX cue raises fatigue"
                  Expect.equal directive.Expression Expression.Troubled "subtle PMX expression"

                  let expired, _ =
                      at
                          300.
                          { observation with
                              CacheAgeSeconds = Some 300. }
                          state

                  Expect.equal expired.Emotion DirectorEmotion.Calm "expiry takes effect without dwell"

              let cue, state = AvatarDirector.step warn state
              Expect.equal cue.Emotion DirectorEmotion.Sleepy "cue established"

              for interruption in
                  [ { warn with HasError = true }
                    { warn with
                        HasDestructiveConfirm = true }
                    { warn with ClickRevision = 1 }
                    { warn with HasQuestion = true }
                    { warn with IsThinking = true }
                    { warn with IsRunningTool = true }
                    { warn with IsStreaming = true }
                    { warn with
                        CompactCompletedRevision = 1 } ] do
                  let interrupted, _ = at 241. interruption state
                  Expect.notEqual interrupted.Emotion DirectorEmotion.Sleepy "active intent takes precedence"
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
          testCase "blink wakeups follow phase changes across single and double blink cycles"
          <| fun () ->
              let atTime time = first { input with NowSeconds = time }

              for start, transitions in
                  [ 0.,
                    [ 3.8, BlinkPhase.HalfClosed
                      3.85, BlinkPhase.Closed
                      3.96, BlinkPhase.HalfClosed
                      4.01, BlinkPhase.Open
                      8., BlinkPhase.HalfClosed ]
                    12.59,
                    [ 12.85, BlinkPhase.HalfClosed
                      12.90, BlinkPhase.Closed
                      13.01, BlinkPhase.HalfClosed
                      13.06, BlinkPhase.Open
                      16.40, BlinkPhase.HalfClosed
                      16.45, BlinkPhase.Closed
                      16.56, BlinkPhase.HalfClosed
                      16.61, BlinkPhase.Open
                      20.60, BlinkPhase.HalfClosed ] ] do
                  let mutable now = start

                  for expectedTime, phase in transitions do
                      let deadline = AvatarDirector.nextBlinkWakeup now (atTime now) |> Option.get
                      Expect.floatClose Accuracy.veryHigh deadline expectedTime "scheduled phase boundary"
                      Expect.notEqual (atTime (deadline - 0.002)).Blink phase "previous phase before the deadline"
                      Expect.equal (atTime deadline).Blink phase "new phase at the deadline"
                      now <- deadline

              for now, expected in [ 3.7995, 3.8; 4.0095, 4.01 ] do
                  let deadline = AvatarDirector.nextBlinkWakeup now (atTime now) |> Option.get
                  Expect.floatClose Accuracy.veryHigh deadline expected "wake at the next boundary within 1 ms"

              Expect.equal (atTime 4.0095).Blink BlinkPhase.HalfClosed "the eyes are still partly closed"
          testCase "dozing and deep concentration have no blink wakeups"
          <| fun () ->
              let dozing =
                  first
                      { input with
                          NowSeconds = 301.
                          InactivitySeconds = 301. }

              Expect.equal dozing.Pose PoseSlot.Doze "the director is asleep"
              Expect.isNone (AvatarDirector.nextBlinkWakeup 301. dozing) "asleep"

              let thinking = { input with IsThinking = true }
              let _, state = AvatarDirector.step thinking AvatarDirector.initial
              let deep, _ = at 8. thinking state
              Expect.isTrue deep.DeepConcentration "the director is in deep concentration"
              Expect.isNone (AvatarDirector.nextBlinkWakeup 8. deep) "deep concentration"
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
          testCase "face dissolves keep just the previous face until completion"
          <| fun () ->
              let output =
                  { first input with
                      Transition = TransitionCurve.FaceDissolve 0.12
                      PreviousFaceKey = Some "calm_open" }

              Expect.equal (AvatarDirector.faceDissolve 0.06 output) (0.5f, Some "calm_open") "half dissolve"
              Expect.equal (AvatarDirector.faceDissolve 0.12 output) (1.f, None) "completed dissolve"

              Expect.equal
                  (AvatarDirector.faceDissolve
                      0.
                      { output with
                          Transition = TransitionCurve.SnappyCut })
                  (1.f, None)
                  "cut"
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
        [ testCase "PNG decode converts a linear ICC profile to premultiplied sRGB bytes"
          <| fun () ->
              use linear = SKColorSpace.CreateSrgbLinear()

              use source =
                  new SKBitmap(SKImageInfo(1, 1, SKColorType.Rgba8888, SKAlphaType.Premul, linear))

              let pixels = source.GetPixelSpan()
              pixels[0] <- 64uy
              pixels[3] <- 255uy
              use image = SKImage.FromBitmap source
              use encoded = image.Encode(SKEncodedImageFormat.Png, 100)
              use codec = SKCodec.Create encoded
              Expect.isFalse codec.Info.ColorSpace.IsSrgb "the fixture PNG carries its linear profile"
              use decoded = CompanionValidation.decodePng (encoded.ToArray()) |> ok
              Expect.isTrue decoded.ColorSpace.IsSrgb "decoded data is tagged sRGB"
              Expect.equal decoded.AlphaType SKAlphaType.Premul "decoded data is premultiplied"
              Expect.equal (decoded.GetPixelSpan()[0]) 137uy "linear red 64 encodes as sRGB red 137"
          testCase "options strict JSON round trip"
          <| fun () ->
              for mode in
                  [ CompanionMode.Auto
                    CompanionMode.Off
                    CompanionMode.Character "whale_2-girl" ] do
                  for display in CellDisplay.Ordered do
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
          testCase "reserved mode names are refused as pack and release IDs"
          <| fun () ->
              for id in [ "auto"; "off"; "AUTO"; "Off" ] do
                  use fixture = new PackFixture()

                  fixture.Manifest(
                      manifest.Replace("\"id\":\"deepseek\"", $"\"id\":\"%s{id}\"", StringComparison.Ordinal)
                  )

                  let root = Path.Combine(fixture.Root, "catalog")
                  let candidate = Path.Combine(root, "candidate")
                  Directory.CreateDirectory candidate |> ignore

                  for file in Directory.GetFiles fixture.Root do
                      File.Copy(file, Path.Combine(candidate, Path.GetFileName file |> nonNull))

                  Expect.equal (CompanionPack.load candidate) (Error "Invalid companion ID.") id

                  Expect.equal
                      (CompanionCatalog.discover root)
                      ([], [ "candidate: Invalid companion ID." ])
                      $"discovery rejects %s{id}"

                  let bytes = packZip fixture ""
                  let spec = { release bytes with Id = id }
                  let installed = Path.Combine(fixture.Root, "installed")

                  Expect.equal
                      (CompanionPackInstaller.installZipBytes installed spec bytes)
                      (Error "Invalid release character ID.")
                      $"installation rejects %s{id}"

                  Expect.isFalse (Directory.Exists installed) "rejection precedes staging"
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
      MotionActive = false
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

          testCase "worker round trips fatigue, Pixel, color, and the stage palette"
          <| fun () ->
              let state =
                  { Scene.initial with
                      Expression = Expression.Troubled
                      Fatigue = 0.73f
                      Mode = AvatarRenderMode.Cell CellDisplay.Pixel
                      Color = StageColor.Mono
                      BackdropColor = 0xf9f0e6u
                      ForegroundColor = 0x10181bu }

              let bytes = WorkerProtocol.encodeRequest (request state)
              Expect.equal bytes.Length 114 "fixed header"
              Expect.equal (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(68, 4))) 4u "Pixel wire code"
              let decoded, _, _, _, _, _ = WorkerProtocol.decodeRequest bytes
              Expect.equal decoded state "round trip"

              for offset, invalid in [ 102, 2u; 106, 0x01000000u; 110, 0xff000000u ] do
                  let corrupted = Array.copy bytes
                  BinaryPrimitives.WriteUInt32LittleEndian(corrupted.AsSpan(offset, 4), invalid)

                  Expect.throwsT<InvalidDataException>
                      (fun () -> WorkerProtocol.decodeRequest corrupted |> ignore)
                      "invalid visual wire fields are rejected"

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
              let completed =
                  { request { Scene.initial with Fatigue = 0.5f } with
                      Animating = false }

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
                        Mode = (AvatarRenderMode.Cell CellDisplay.Braille) }
                    { current.State with
                        Color = StageColor.Mono }
                    { current.State with
                        BackdropColor = 0xf9f0e6u }
                    { current.State with
                        ForegroundColor = 0x10181bu }
                    { current.State with
                        Composition = Composition.Close } ] do
                  Expect.isFalse
                      (FrameAcceptance.accepts { current with State = state } completed)
                      "discrete intent mismatch" ]

let private wingedPortrait (fixture: PackFixture) =
    fixture.Manifest(
        manifest
            .Replace("\"x\":8,\"y\":4", "\"x\":8,\"y\":8")
            .Replace("\"natural\":\"pose.png\"", "\"natural\":\"pose.png\",\"proud\":\"proud.png\"")
    )

    for file in [ "pose.png"; "proud.png" ] do
        use bitmap = new SKBitmap(32, 48)
        use canvas = new SKCanvas(bitmap)
        canvas.Clear SKColors.Transparent
        use paint = new SKPaint(Color = SKColors.Coral)
        canvas.DrawRect(SKRect(5.f, 6.f, 27.f, 46.f), paint)

        if file = "proud.png" then
            paint.Color <- SKColors.Red
            canvas.DrawRect(SKRect(0.f, 0.f, 6.f, 4.f), paint)
            canvas.DrawRect(SKRect(26.f, 0.f, 32.f, 4.f), paint)
            canvas.DrawRect(SKRect(12.f, 8.f, 20.f, 12.f), paint)
            paint.Color <- SKColors.White.WithAlpha 25uy
            canvas.DrawRect(SKRect(14.f, 2.f, 18.f, 4.f), paint)

        use image = SKImage.FromBitmap bitmap
        use png = image.Encode(SKEncodedImageFormat.Png, 100)
        File.WriteAllBytes(Path.Combine(fixture.Root, file), png.ToArray())

    fixture.Load()

let private renderRequest pack =
    { Pack = pack
      Pose = PoseSlot.Natural
      FaceKey = "calm_open"
      PreviousFaceKey = None
      DissolveProgress = 1.f
      Emote = EmoteOverlay.NoEmote
      EmotesEnabled = true
      Columns = 12
      Rows = 6
      CellPixelWidth = 4
      CellPixelHeight = 8
      Mode = CellDisplay.Chars
      Color = StageColor.Color
      BackdropColor = struct (18uy, 22uy, 31uy)
      ForegroundColor = struct (232uy, 246uy, 245uy) }

let private cellBuffer (image: TerminalFrame.Image) =
    let buffer = CellBuffer(image.Width, image.Height)

    let bounds =
        { X = 0
          Y = 0
          Width = image.Width
          Height = image.Height }

    image.Draw(Painter(buffer, bounds, bounds))
    buffer

let private cellStyles image =
    let cells = cellBuffer image

    [ for y in 0 .. cells.Height - 1 do
          for x in 0 .. cells.Width - 1 -> cells[x, y].Style ]

let private encodeWithColor bitmap placement cellWidth cellHeight mode color backdrop foreground columns rows =
    use cells = new CellFrame(columns, rows)

    CompanionEncoder.encode
        CompanionEncoder.packagedAtlas
        bitmap
        placement
        cellWidth
        cellHeight
        mode
        color
        backdrop
        foreground
        cells

    cells.Words.ToArray()

let private encodeBitmap bitmap placement cellWidth cellHeight mode backdrop foreground columns rows =
    encodeWithColor bitmap placement cellWidth cellHeight mode StageColor.Color backdrop foreground columns rows

let private encoderAlgorithmTests =
    let dark = struct (18uy, 22uy, 31uy)
    let light = struct (245uy, 241uy, 233uy)
    let ink = struct (95uy, 240uy, 205uy)

    let pixel backdrop bitmap =
        encodeBitmap bitmap (SKRect.Create(0.f, 0.f, 12.f, 24.f)) 4 8 CellDisplay.Pixel backdrop ink 3 3

    let lab = GlyphFitter.unpackLab

    testList
        "encoder algorithms"
        [ testCase "Chars reconstructs a binary atlas mask and preserves faint coverage"
          <| fun () ->
              use bitmap = new SKBitmap(24, 16, SKColorType.Rgba8888, SKAlphaType.Premul)
              use canvas = new SKCanvas(bitmap)
              canvas.Clear SKColors.Transparent
              use paint = new SKPaint(Color = SKColors.Red)
              canvas.DrawRect(SKRect(0.f, 0.f, 8.f, 8.f), paint)
              paint.Color <- SKColors.Blue
              canvas.DrawRect(SKRect(0.f, 8.f, 8.f, 16.f), paint)
              paint.Color <- SKColors.White.WithAlpha 1uy
              canvas.DrawRect(SKRect(8.f, 0.f, 16.f, 16.f), paint)

              let words =
                  encodeBitmap bitmap (SKRect.Create(24.f, 16.f)) 8 16 CellDisplay.Chars dark ink 3 1

              Expect.sequenceEqual
                  words[..3]
                  [| 0x2580u; 0xff0000u; 0x0000ffu; 1u |]
                  "the atlas reconstructs both colors"

              Expect.equal words[5] 0x20u "faint flat art uses Space"
              Expect.equal words[8] 1u "any sampled coverage remains pickable"
              Expect.sequenceEqual words[10..13] [| 0x20u; 0x12161fu; 0x12161fu; 0u |] "fully empty cell"
          testCase "Chars filters in linear premultiplied light when shrinking or enlarging"
          <| fun () ->
              use bitmap = new SKBitmap(16, 16, SKColorType.Rgba8888, SKAlphaType.Premul)
              use canvas = new SKCanvas(bitmap)
              canvas.Clear SKColors.Transparent
              use paint = new SKPaint(Color = SKColors.Red)

              for x in 0..2..14 do
                  canvas.DrawRect(SKRect(float32 x, 0.f, float32 (x + 1), 16.f), paint)

              let words =
                  encodeBitmap
                      bitmap
                      (SKRect.Create(8.f, 16.f))
                      8
                      16
                      CellDisplay.Chars
                      (struct (0uy, 0uy, 255uy))
                      ink
                      1
                      1

              Expect.sequenceEqual
                  words[..3]
                  [| 0x20u; 0xbc00bcu; 0xbc00bcu; 1u |]
                  "half-covered red blends with blue in linear light"

              use small = new SKBitmap(2, 2, SKColorType.Rgba8888, SKAlphaType.Premul)
              use screen = new SKCanvas(small)
              screen.Clear(SKColor(128uy, 64uy, 32uy, 128uy))

              let words =
                  encodeBitmap
                      small
                      (SKRect.Create(-8.f, -16.f, 32.f, 64.f))
                      8
                      16
                      CellDisplay.Chars
                      (struct (0uy, 0uy, 0uy))
                      ink
                      1
                      1

              Expect.sequenceEqual
                  words[..3]
                  [| 0x20u; 0x5c2c14u; 0x5c2c14u; 1u |]
                  "premultiplied bytes are unassociated before linearization"
          testCase "Pixel region clamps writes and matches full-frame guards across strips"
          <| fun () ->
              use bitmap = new SKBitmap(270, 40, SKColorType.Rgba8888, SKAlphaType.Premul)
              use canvas = new SKCanvas(bitmap)
              use paint = new SKPaint(Color = SKColors.OrangeRed)
              canvas.Clear SKColors.Transparent
              canvas.DrawRect(SKRect(248.f, 2.f, 270.f, 36.f), paint)
              paint.Color <- SKColors.Blue
              canvas.DrawRect(SKRect(254.f, 9.f, 260.f, 24.f), paint)
              canvas.Flush()

              let placement = SKRect.Create(-1.625f, -3.375f, 265.5f, 36.75f)
              let full = encodeBitmap bitmap placement 4 8 CellDisplay.Pixel dark ink 65 4
              use cells = new CellFrame(65, 4)
              cells.Buffer.AsSpan().Fill UInt32.MaxValue

              CompanionEncoder.encodeRegion
                  CompanionEncoder.packagedAtlas
                  bitmap
                  placement
                  4
                  8
                  CellDisplay.Pixel
                  StageColor.Color
                  dark
                  ink
                  cells
                  (SKRectI(63, -1, 68, 2))

              let actual = cells.Words.ToArray()

              for row = 0 to 3 do
                  for col = 0 to 64 do
                      let start = (row * 65 + col) * 5

                      for i = start to start + 4 do
                          let expected = if row < 2 && col >= 63 then full[i] else UInt32.MaxValue
                          Expect.equal actual[i] expected "only the clamped rectangle's five words change"
          testCase "Pixel packs RGB555 upper and lower halves and uses an inclusive half-alpha cutoff"
          <| fun () ->
              use bitmap = new SKBitmap(12, 24, SKColorType.Rgba8888, SKAlphaType.Premul)
              use canvas = new SKCanvas(bitmap)
              use paint = new SKPaint(Color = SKColors.Blue)
              canvas.Clear SKColors.Red
              canvas.DrawRect(SKRect(0.f, 12.f, 12.f, 24.f), paint)
              let words = pixel dark bitmap

              Expect.sequenceEqual
                  words[20..23]
                  [| 0x2580u; 0xff0000u; 0x0000ffu; 1u |]
                  "upper red and lower blue use the RGB word order"

              canvas.Clear SKColors.Transparent
              paint.Color <- SKColors.White
              canvas.DrawRect(SKRect(4.f, 8.f, 6.f, 12.f), paint)
              paint.Color <- SKColors.White.WithAlpha 127uy
              canvas.DrawRect(SKRect(4.f, 12.f, 8.f, 16.f), paint)
              let words = pixel dark bitmap
              Expect.equal words[20] 0x2580u "exactly half the upper footprint survives"
              Expect.notEqual words[21] 0x12161fu "covered upper pixel gets art color"
              Expect.equal words[22] 0x12161fu "subthreshold lower pixel clears to exact backdrop"
              Expect.equal words[23] 1u "one surviving half permits picking"
              canvas.Clear(SKColors.White.WithAlpha 127uy)
              let words = pixel dark bitmap
              Expect.sequenceEqual words[20..23] [| 0x20u; 0x12161fu; 0x12161fu; 0u |] "both halves cut out"
          for color in StageColor.Ordered do
              testCase $"Pixel %A{color} includes exact half coverage after box reduction"
              <| fun () ->
                  use bitmap = new SKBitmap(48, 8, SKColorType.Rgba8888, SKAlphaType.Premul)
                  use canvas = new SKCanvas(bitmap)
                  use paint = new SKPaint(Color = SKColors.Red)
                  canvas.Clear SKColors.Transparent
                  canvas.DrawRect(SKRect(0.f, 0.f, 24.f, 4.f), paint)

                  let encode () =
                      encodeWithColor bitmap (SKRect.Create(4.f, 8.f)) 4 8 CellDisplay.Pixel color dark ink 1 1

                  let half = encode ()
                  Expect.equal half[0] 0x2580u "12-source-pixel taps retain the exact cutoff"
                  Expect.notEqual half[1] 0x12161fu "upper half has visible red ink"
                  Expect.equal half[2] 0x12161fu "lower half stays backdrop"

                  paint.BlendMode <- SKBlendMode.Clear
                  canvas.DrawRect(SKRect(0.f, 0.f, 1.f, 1.f), paint)
                  let less = encode ()
                  Expect.equal less[3] 0u "a one-texel reduction falls strictly below half coverage"

              testCase $"Pixel %A{color} retains the half-alpha box average of byte texels"
              <| fun () ->
                  use bitmap = new SKBitmap(16, 8, SKColorType.Rgba8888, SKAlphaType.Premul)
                  let pixels = bitmap.GetPixelSpan()
                  pixels.Clear()
                  let alphas = [| 0uy; 10uy; 250uy; 250uy |]

                  for y in 0..3 do
                      for x in 0..15 do
                          let i = y * bitmap.RowBytes + x * 4
                          let alpha = alphas[x % 4]
                          pixels[i] <- alpha
                          pixels[i + 3] <- alpha

                  let placement = SKRect.Create(4.f, 8.f)

                  let half = encodeWithColor bitmap placement 4 8 CellDisplay.Pixel color dark ink 1 1

                  Expect.equal half[0] 0x2580u "the upper half's 510/1020 coverage reaches the cutoff"
                  Expect.equal half[3] 1u "half coverage remains visible"
                  Expect.equal half[2] (GlyphFitter.rgbWord dark) "the transparent lower half stays backdrop"

          testCase "Pixel sel-out darkens the silhouette, preserves ink, and samples beyond the viewport"
          <| fun () ->
              use bitmap = new SKBitmap(20, 32, SKColorType.Rgba8888, SKAlphaType.Premul)
              use canvas = new SKCanvas(bitmap)
              use paint = new SKPaint(Color = SKColors.Coral)
              canvas.Clear SKColors.Transparent
              canvas.DrawRect(SKRect(4.f, 4.f, 16.f, 28.f), paint)

              let encode placement columns rows =
                  encodeBitmap bitmap placement 4 8 CellDisplay.Pixel dark ink columns rows

              let whole = encode (SKRect.Create(20.f, 32.f)) 5 4
              let clipped = encode (SKRect.Create(-8.f, -8.f, 20.f, 32.f)) 1 2
              let outline = whole[(5 + 1) * 5 + 1]
              let interior = whole[(5 + 2) * 5 + 1]
              Expect.isGreaterThan ((lab interior).X - (lab outline).X) 0.055f "selective outline visibly darkens"
              Expect.equal clipped[1] interior "offscreen neighbors prevent a false outline at the viewport edge"

              paint.Color <- SKColors.Black
              canvas.DrawRect(SKRect(4.f, 8.f, 8.f, 12.f), paint)
              let withInk = encode (SKRect.Create(20.f, 32.f)) 5 4
              Expect.equal withInk[(5 + 1) * 5 + 1] 0u "an edge already darker than the outline keeps its ink"
          testCase "Pixel retains connected dark ink and an isolated catchlight on a surviving footprint"
          <| fun () ->
              use bitmap = new SKBitmap(12, 24, SKColorType.Rgba8888, SKAlphaType.Premul)
              use canvas = new SKCanvas(bitmap)
              use paint = new SKPaint(Color = SKColors.Black)
              let render () = (pixel dark bitmap)[21] |> lab |> _.X

              canvas.Clear(SKColor(170uy, 170uy, 170uy))
              paint.Color <- SKColors.Black
              canvas.DrawRect(SKRect(4.f, 8.f, 5.f, 9.f), paint)
              canvas.DrawRect(SKRect(5.f, 9.f, 6.f, 10.f), paint)
              let diagonal = render ()
              canvas.Clear(SKColor(170uy, 170uy, 170uy))
              canvas.DrawRect(SKRect(4.f, 8.f, 6.f, 9.f), paint)
              Expect.isGreaterThan (diagonal - render ()) 0.1f "only four-connected ink is reinforced"

              canvas.Clear(SKColor(65uy, 65uy, 65uy))
              let plain = render ()
              paint.Color <- SKColors.White
              canvas.DrawRect(SKRect(4.f, 8.f, 5.f, 9.f), paint)
              Expect.isGreaterThan (render () - plain) 0.35f "an isolated bright catchlight survives reduction"
          testCase "Pixel keeps a retained catchlight on a silhouette edge"
          <| fun () ->
              use bitmap = new SKBitmap(20, 32, SKColorType.Rgba8888, SKAlphaType.Premul)
              use canvas = new SKCanvas(bitmap)
              canvas.Clear SKColors.Transparent
              use paint = new SKPaint(Color = SKColor(65uy, 65uy, 65uy))
              canvas.DrawRect(SKRect(4.f, 4.f, 16.f, 28.f), paint)

              let edge, center = (5 + 1) * 5 + 1, (5 + 2) * 5 + 1

              let render () =
                  encodeBitmap bitmap (SKRect.Create(20.f, 32.f)) 4 8 CellDisplay.Pixel dark ink 5 4

              let plain = render ()
              Expect.isLessThan (lab plain[edge]).X (lab plain[center]).X "the untreated silhouette is outlined"
              paint.Color <- SKColors.White
              canvas.DrawRect(SKRect(4.f, 8.f, 5.f, 9.f), paint)
              canvas.DrawRect(SKRect(8.f, 8.f, 9.f, 9.f), paint)
              let highlighted = render ()
              Expect.equal highlighted[edge] highlighted[center] "the edge retains the same catchlight as the interior"
              Expect.isGreaterThan ((lab highlighted[edge]).X - (lab plain[edge]).X) 0.35f "the catchlight stays bright"
          for backdrop, neutral in [ dark, 0.88f; light, 0.12f ] do
              testCase $"Mono cell modes use the neutral, naturally ordered fallback on %A{backdrop}"
              <| fun () ->
                  use bitmap = new SKBitmap(24, 16, SKColorType.Rgba8888, SKAlphaType.Premul)
                  use canvas = new SKCanvas(bitmap)
                  use paint = new SKPaint(Color = SKColors.Black)
                  canvas.Clear SKColors.Transparent
                  canvas.DrawRect(SKRect(0.f, 0.f, 8.f, 16.f), paint)
                  paint.Color <- SKColors.White
                  canvas.DrawRect(SKRect(8.f, 0.f, 16.f, 16.f), paint)

                  let paper = GlyphFitter.rgbWord backdrop
                  let paperL = (lab paper).X
                  let low, high = min paperL neutral, max paperL neutral

                  let ramp t =
                      let lightness = low + (high - low) * (0.06f + 0.88f * t)
                      GlyphFitter.packLab (System.Numerics.Vector3(lightness, 0.f, 0.f))

                  // Use paper as ink to force the fallback; the 8-pixel pitch gives each cell solid source color.
                  for mode in [ CellDisplay.Chars; CellDisplay.Pixel ] do
                      let words =
                          encodeWithColor
                              bitmap
                              (SKRect.Create(24.f, 16.f))
                              8
                              16
                              mode
                              StageColor.Mono
                              backdrop
                              backdrop
                              3
                              1

                      Expect.equal words[1] (ramp 0.f) "black maps to the inset dark endpoint"

                      if mode = CellDisplay.Chars then
                          Expect.equal words[6] (ramp 1.f) "white maps to the inset light endpoint"

                      Expect.isGreaterThan
                          ((lab words[6]).X - (lab words[1]).X)
                          0.45f
                          "bright art stays bright on both palettes"

                      Expect.sequenceEqual
                          words[10..13]
                          [| 0x20u; paper; paper; 0u |]
                          "transparent matte and picking stay exact"

                  canvas.Clear(SKColors.White.WithAlpha 128uy)

                  let half =
                      encodeWithColor
                          bitmap
                          (SKRect.Create(24.f, 16.f))
                          8
                          16
                          CellDisplay.Chars
                          StageColor.Mono
                          backdrop
                          backdrop
                          3
                          1

                  let mapped = low + (high - low) * 0.94f
                  let inkLinear = System.Numerics.Vector3(mapped * mapped * mapped)
                  let paperLinear = GlyphFitter.unpackLinear paper
                  let mix = 128.f / 255.f
                  let expected = GlyphFitter.packLinear (inkLinear * mix + paperLinear * (1.f - mix))

                  Expect.sequenceEqual
                      half[..3]
                      [| 0x20u; expected; expected; 1u |]
                      "Chars maps straight sprite lightness before compositing alpha"

                  canvas.Clear SKColors.Transparent
                  paint.Color <- SKColors.White
                  canvas.DrawRect(SKRect(0.f, 0.f, 8.f, 8.f), paint)
                  paint.Color <- SKColors.Black
                  canvas.DrawRect(SKRect(0.f, 8.f, 8.f, 16.f), paint)

                  let fit =
                      encodeWithColor
                          bitmap
                          (SKRect.Create(24.f, 16.f))
                          8
                          16
                          CellDisplay.Chars
                          StageColor.Mono
                          backdrop
                          backdrop
                          3
                          1

                  Expect.sequenceEqual
                      fit[..3]
                      [| 0x2580u; ramp 1.f; ramp 0.f; 1u |]
                      "continuous Mono samples use the half block atlas fit"

          for backdrop, themeInk in [ dark, ink; light, struct (40uy, 83uy, 76uy) ] do
              testCase $"Pixel Mono retains ink and edge catchlights with an exact matte on %A{backdrop}"
              <| fun () ->
                  use bitmap = new SKBitmap(20, 32, SKColorType.Rgba8888, SKAlphaType.Premul)
                  use canvas = new SKCanvas(bitmap)
                  use paint = new SKPaint(Color = SKColor(65uy, 65uy, 65uy))
                  canvas.Clear SKColors.Transparent
                  canvas.DrawRect(SKRect(4.f, 4.f, 16.f, 28.f), paint)

                  let edge, center = (5 + 1) * 5 + 1, (5 + 2) * 5 + 1

                  let encode () =
                      encodeWithColor
                          bitmap
                          (SKRect.Create(20.f, 32.f))
                          4
                          8
                          CellDisplay.Pixel
                          StageColor.Mono
                          backdrop
                          themeInk
                          5
                          4

                  let plain = encode ()
                  Expect.isLessThan (lab plain[edge]).X (lab plain[center]).X "sel-out floors the edge"
                  Expect.equal plain[6] (GlyphFitter.rgbWord backdrop) "uncovered half keeps exact paper"

                  paint.Color <- SKColors.White
                  canvas.DrawRect(SKRect(4.f, 8.f, 5.f, 9.f), paint)
                  canvas.DrawRect(SKRect(8.f, 8.f, 9.f, 9.f), paint)
                  let bright = encode ()
                  Expect.equal bright[edge] bright[center] "catchlights use the same ceiling on an edge or interior"
                  Expect.isGreaterThan ((lab bright[edge]).X - (lab plain[edge]).X) 0.13f "catchlights stay bright"

                  paint.Color <- SKColor(170uy, 170uy, 170uy)
                  canvas.DrawRect(SKRect(4.f, 4.f, 16.f, 28.f), paint)
                  paint.Color <- SKColors.Black
                  canvas.DrawRect(SKRect(8.f, 8.f, 9.f, 9.f), paint)
                  canvas.DrawRect(SKRect(9.f, 9.f, 10.f, 10.f), paint)
                  let diagonal = encode ()
                  paint.Color <- SKColor(170uy, 170uy, 170uy)
                  canvas.DrawRect(SKRect(9.f, 9.f, 10.f, 10.f), paint)
                  paint.Color <- SKColors.Black
                  canvas.DrawRect(SKRect(9.f, 8.f, 10.f, 9.f), paint)
                  let connected = encode ()

                  Expect.isLessThan
                      (lab connected[center]).X
                      (lab diagonal[center]).X
                      "connected ink takes the darker quantization"

          for color in StageColor.Ordered do
              testCase $"Pixel %A{color} ordered dither stays fixed across blink and viewport crop"
              <| fun () ->
                  use fixture = new PackFixture()
                  let gray = SKColor(102uy, 102uy, 102uy)
                  writePng (Path.Combine(fixture.Root, "pose.png")) 32 48 gray false
                  writePng (Path.Combine(fixture.Root, "blink.png")) 16 12 SKColors.Black false
                  fixture.Manifest(manifest.Replace("\"weary_open\":", "\"calm_blink\":\"blink.png\",\"weary_open\":"))

                  use renderer = new CompanionRenderer()

                  let req =
                      { renderRequest (fixture.Load()) with
                          Columns = 28
                          Rows = 24
                          Mode = CellDisplay.Pixel
                          Color = color }

                  let openEyes = renderer.Render req |> cellBuffer
                  let blink = renderer.Render { req with FaceKey = "calm_blink" } |> cellBuffer
                  Expect.notEqual openEyes[14, 4].Style blink[14, 4].Style "eyes changed"

                  let colors =
                      [ for y in 14..17 do
                            for x in 12..15 do
                                let cell = openEyes[x, y]
                                Expect.equal blink[x, y] cell "the unedited body keeps the same ordered pattern"
                                yield cell.Style.Foreground ]

                  if color = StageColor.Color then
                      Expect.equal
                          (Set.ofList colors)
                          (Set.ofList [ Rgb(99uy, 99uy, 99uy); Rgb(107uy, 107uy, 107uy) ])
                          "smooth interior uses both enclosing RGB555 levels"
                  else
                      Expect.hasLength (Set.ofList colors) 2 "smooth interior uses both enclosing ramp entries"

                  use bitmap = new SKBitmap(280, 240, SKColorType.Rgba8888, SKAlphaType.Premul)
                  use canvas = new SKCanvas(bitmap)
                  canvas.Clear gray

                  let encode placement columns rows =
                      encodeWithColor bitmap placement 4 8 CellDisplay.Pixel color dark ink columns rows

                  let full = encode (SKRect.Create(280.f, 240.f)) 70 30
                  let cropped = encode (SKRect.Create(-252.f, -40.f, 280.f, 240.f)) 5 5

                  for y in 0..4 do
                      for x in 0..4 do
                          let a, b = ((y + 5) * 70 + x + 63) * 5, (y * 5 + x) * 5

                          Expect.sequenceEqual
                              full[a .. a + 3]
                              cropped[b .. b + 3]
                              "crop matches the sprite phase across strips and bands"
          for color in StageColor.Ordered do
              testCase $"Braille %A{color} carves dark ink on dark backdrops and retains it on light ones"
              <| fun () ->
                  use bitmap = new SKBitmap(16, 32, SKColorType.Rgba8888, SKAlphaType.Premul)
                  use canvas = new SKCanvas(bitmap)
                  canvas.Clear(SKColor(221uy, 221uy, 221uy))

                  let encode backdrop =
                      encodeWithColor bitmap (SKRect.Create(16.f, 32.f)) 8 16 CellDisplay.Braille color backdrop ink 2 2

                  let plainDark, plainLight = encode dark, encode light
                  use paint = new SKPaint(Color = SKColors.Black)

                  for y in 0..4..28 do
                      canvas.DrawRect(SKRect(4.f, float32 y, 5.f, float32 (y + 4)), paint)

                  let linedDark, linedLight = encode dark, encode light

                  let dots (words: uint32 array) x =
                      System.Numerics.BitOperations.PopCount(words[x * 5] - 0x2800u)

                  Expect.isLessThan (dots linedDark 0) (dots plainDark 0) "dark line opens unlit gaps"
                  Expect.isGreaterThan (dots linedLight 0) (dots plainLight 0) "dark line becomes ink on light paper"
                  Expect.equal linedDark[2] 0x12161fu "dark background remains exact"
                  Expect.equal linedLight[2] 0xf5f1e9u "light background remains exact"
                  Expect.equal linedDark[3] 1u "stipple keeps art pickable"

              testCase $"Braille %A{color} ignores one-alpha stray dots and dark taps"
              <| fun () ->
                  use bitmap = new SKBitmap(8, 16, SKColorType.Rgba8888, SKAlphaType.Premul)
                  use canvas = new SKCanvas(bitmap)

                  let encode () =
                      encodeWithColor bitmap (SKRect.Create(8.f, 16.f)) 8 16 CellDisplay.Braille color dark ink 1 1

                  canvas.Clear(SKColors.White.WithAlpha 1uy)
                  let faint = encode ()

                  Expect.sequenceEqual
                      faint[..3]
                      [| 0x20u; 0x12161fu; 0x12161fu; 0u |]
                      "faint pixels are neither drawn nor pickable"

                  let replaceTap color =
                      canvas.Clear SKColors.White

                      for y in 0..4..12 do
                          for x in 0..4..4 do
                              bitmap.SetPixel(x, y, color)

                      (encode ())[0]

                  let before = replaceTap SKColors.Transparent
                  let after = replaceTap (SKColors.Black.WithAlpha 1uy)
                  Expect.equal after before "isolated one-alpha black taps do not carve dots out of opaque white"
          testCase "Mono uses the theme ink's chroma and contrast while Braille keeps sprite hue"
          <| fun () ->
              use bitmap = new SKBitmap(8, 16, SKColorType.Rgba8888, SKAlphaType.Premul)
              use canvas = new SKCanvas(bitmap)
              canvas.Clear SKColors.Coral

              for backdrop, ink in [ dark, ink; light, struct (40uy, 83uy, 76uy) ] do
                  let encode color =
                      encodeWithColor bitmap (SKRect.Create(8.f, 16.f)) 8 16 CellDisplay.Braille color backdrop ink 1 1

                  let mono, braille = encode StageColor.Mono, encode StageColor.Color
                  Expect.equal mono[0] braille[0] "dot masks share the same halftoning"
                  let theme = GlyphFitter.rgbWord ink |> lab
                  let paper = GlyphFitter.rgbWord backdrop |> lab
                  let tone = lab mono[1]
                  let mix = (tone.X - paper.X) / (theme.X - paper.X)
                  let spriteL = (lab 0xff7f50u).X
                  let expected = 0.38f + 0.36f * (if paper.X >= 0.5f then 1.f - spriteL else spriteL)
                  Expect.isLessThan (abs (mix - expected)) 0.008f "matches the legacy Braille Mono ramp"
                  Expect.equal mono[2] (GlyphFitter.rgbWord backdrop) "Mono leaves the exact backdrop"
                  Expect.equal mono[3] braille[3] "identical picking"
                  Expect.isLessThan (abs (tone.Y * theme.Z - tone.Z * theme.Y)) 0.0003f "theme hue is preserved"
                  Expect.isLessThan (tone.Y * (lab braille[1]).Y) 0.f "colored Braille retains coral rather than teal" ]

let private rendererTests =
    testList
        "renderer"
        [ testCase "narrow stage yields"
          <| fun () ->
              Expect.isFalse (CompanionRenderer.shouldRender 19 8) "narrow"
              Expect.isFalse (CompanionRenderer.shouldRender 20 7) "short"
              Expect.isTrue (CompanionRenderer.shouldRender 20 8) "minimum"
          testList
              "encoders"
              [ for mode in CellDisplay.Ordered do
                    for backdrop, foreground in
                        [ struct (18uy, 22uy, 31uy), struct (232uy, 246uy, 245uy)
                          struct (245uy, 241uy, 233uy), struct (40uy, 83uy, 76uy) ] do
                        testCase $"%A{mode} toggles and reuses Color and Mono on %A{backdrop}"
                        <| fun () ->
                            use fixture = new PackFixture()
                            use renderer = new CompanionRenderer()

                            let request =
                                { renderRequest (fixture.Load()) with
                                    Mode = mode
                                    BackdropColor = backdrop
                                    ForegroundColor = foreground }

                            let monoRequest = { request with Color = StageColor.Mono }

                            let colored = renderer.Render request
                            let mono = renderer.Render monoRequest
                            Expect.equal renderer.CacheMisses 2L "color separates cache entries"

                            Expect.isTrue
                                (obj.ReferenceEquals(colored, renderer.Render request))
                                "returning to Color reuses its frame"

                            Expect.isTrue
                                (obj.ReferenceEquals(mono, renderer.Render monoRequest))
                                "returning to Mono reuses its frame"

                            Expect.equal renderer.CacheHits 2L "both colors reuse encoded frames"

                            let struct (r, g, b) = backdrop
                            let paper = Rgb(r, g, b)
                            let coloredCells = cellBuffer colored
                            let monoCells = cellBuffer mono

                            Expect.notEqual
                                monoCells[6, 3].Style
                                coloredCells[6, 3].Style
                                "color change reaches the image"

                            for image, cells in [ colored, coloredCells; mono, monoCells ] do
                                Expect.equal (image.Width, image.Height) (12, 6) "cell dimensions"

                                Expect.equal
                                    (image.Hit(6, 3))
                                    (struct (0, 1.f - 3.5f / 6.f))
                                    "visible art is pickable at its row center"

                                let struct (material, _) = image.Hit(0, 0)
                                Expect.equal material -1 "transparent background not clickable"
                                Expect.isNone image.GraphicsPayload "cell frame"
                                Expect.equal cells[0, 0].Text " " "transparent margin is space"
                                Expect.equal cells[0, 0].Style.Foreground paper "empty foreground is the exact backdrop"
                                Expect.equal cells[0, 0].Style.Background paper "empty background is the exact backdrop"

                                match mode with
                                | CellDisplay.Chars -> Expect.equal cells[6, 3].Text " " "flat art uses Space"
                                | CellDisplay.Pixel ->
                                    Expect.equal cells[6, 3].Text "▀" "logical pixels use a half block"
                                | CellDisplay.Braille ->
                                    let code = Char.ConvertToUtf32(cells[6, 3].Text, 0)
                                    Expect.isTrue (code > 0x2800 && code <= 0x28ff) "visible Braille dots"
                                    Expect.equal cells[6, 3].Style.Background paper "Braille leaves exact paper"

                            for y in 0..5 do
                                for x in 0..11 do
                                    Expect.equal (colored.Hit(x, y)) (mono.Hit(x, y)) "color keeps the pick mask"

                                    if mode = CellDisplay.Braille then
                                        Expect.equal
                                            coloredCells[x, y].Text
                                            monoCells[x, y].Text
                                            "all Braille dot masks match"

                            if mode = CellDisplay.Chars then
                                Expect.equal
                                    coloredCells[6, 3].Style.Background
                                    (Rgb(220uy, 160uy, 100uy))
                                    "exact flat sprite color" ]
          testCase "asset revisions refresh both bitmap and frame caches at the same paths"
          <| fun () ->
              use fixture = new PackFixture()
              use renderer = new CompanionRenderer()
              let original = fixture.Load()
              Expect.equal (fixture.Load()).AssetRevision original.AssetRevision "revision is deterministic"

              let req =
                  { renderRequest original with
                      FaceKey = "missing" }

              let first = renderer.Render req

              let pixel image =
                  let cells = cellBuffer image
                  cells[6, 3].Style.Foreground

              Expect.equal (pixel first) (Rgb(220uy, 160uy, 100uy)) "original artwork"
              writePng original.Poses[PoseSlot.Natural] 32 48 SKColors.Magenta true
              let updated = fixture.Load()
              Expect.notEqual updated.AssetRevision original.AssetRevision "content changes revision"
              let next = renderer.Render { req with Pack = updated }
              Expect.equal (pixel next) (Rgb(255uy, 0uy, 255uy)) "retained renderer decodes new artwork"
              Expect.equal renderer.CacheMisses 2L "new revision misses frame cache"
              Expect.equal (pixel first) (Rgb(220uy, 160uy, 100uy)) "published old frame stays immutable"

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
                                    Mode = CellDisplay.Braille
                                    FaceKey = "missing"
                                    BackdropColor = backdrop }

                        let cells = cellBuffer image

                        let visible =
                            [ for y in 0 .. image.Height - 1 do
                                  for x in 0 .. image.Width - 1 do
                                      if Char.ConvertToUtf32(cells[x, y].Text, 0) > 0x2800 then
                                          yield cells[x, y] ]

                        Expect.isNonEmpty visible "contrasting sprite has visible dots"
                        Expect.equal cells[6, 3].Text "⣿" "opaque interior lights every dot"

                        Expect.equal
                            cells[6, 3].Style.Foreground
                            (Rgb(color.Red, color.Green, color.Blue))
                            "lit samples set foreground"

                        Expect.equal
                            (let struct (material, _) = image.Hit(6, 3) in material)
                            0
                            "visible sprite is clickable" ]

          testCase "transparent natural pose uses the canvas and respects the alpha cutoff"
          <| fun () ->
              use fixture = new PackFixture()
              let path = Path.Combine(fixture.Root, "pose.png")
              writePng path 32 48 (SKColor(255uy, 255uy, 255uy, 25uy)) true
              let empty = fixture.Load()
              Expect.equal empty.NaturalBounds (SKRect.Create(32.f, 48.f)) "subthreshold pixels use the full canvas"
              Expect.equal empty.HeadBounds.Top 4.f "transparent columns retain the face top"
              writePng path 32 48 (SKColor(255uy, 255uy, 255uy, 26uy)) true
              Expect.equal (fixture.Load()).NaturalBounds (SKRect(4.f, 2.f, 28.f, 48.f)) "threshold is inclusive"

          testCase "an exterior pixel touching the exact head boundary cannot raise the head top"
          <| fun () ->
              use fixture = new PackFixture()
              fixture.Manifest(manifest.Replace("\"x\":8,\"y\":4,\"width\":16", "\"x\":13,\"y\":4,\"width\":10"))
              use bitmap = new SKBitmap(56, 48, SKColorType.Rgba8888, SKAlphaType.Premul)
              use canvas = new SKCanvas(bitmap)
              canvas.Clear SKColors.Transparent
              use paint = new SKPaint(Color = SKColors.White)
              canvas.DrawRect(SKRect(20.f, 1.f, 21.f, 2.f), paint)
              use image = SKImage.FromBitmap bitmap
              use png = image.Encode(SKEncodedImageFormat.Png, 100)
              File.WriteAllBytes(Path.Combine(fixture.Root, "pose.png"), png.ToArray())
              let pack = fixture.Load()
              Expect.isFalse pack.NaturalBounds.IsEmpty "the pose contributes opaque art"
              Expect.equal pack.HeadBounds.Left 12.f "protected left boundary"

              Expect.isGreaterThan
                  (21.f * (32.f / 56.f))
                  pack.HeadBounds.Left
                  "float32 scaling rounds the exterior edge inward"

              Expect.equal pack.HeadBounds.Top 4.f "touching at x = 12 does not overlap"
          testCase "one head-protected transform fills physical viewports across poses"
          <| fun () ->
              use fixture = new PackFixture()
              let root = fixture.Root

              fixture.Manifest(
                  manifest
                      .Replace("\"x\":8,\"y\":4", "\"x\":11,\"y\":8")
                      .Replace("\"rotation_deg\":0", "\"rotation_deg\":25")
                      .Replace("\"natural\":\"pose.png\"", "\"natural\":\"pose.png\",\"proud\":\"proud.png\"")
              )
              // The pose PNG is twice the manifest resolution. Red hair rises and widens on the proud pose.
              for pose in [ "pose"; "proud" ] do
                  use bitmap = new SKBitmap(64, 96)
                  use canvas = new SKCanvas(bitmap)
                  canvas.Clear SKColors.Transparent
                  use paint = new SKPaint(Color = SKColors.Coral)
                  canvas.DrawRect(SKRect(10.f, 20.f, 54.f, 88.f), paint)
                  paint.Color <- SKColors.Red
                  let inset = if pose = "proud" then 0.f else 4.f
                  canvas.DrawRect(SKRect(18.f + inset, 6.f + inset, 46.f - inset, 20.f), paint)
                  use image = SKImage.FromBitmap bitmap
                  use png = image.Encode(SKEncodedImageFormat.Png, 100)
                  File.WriteAllBytes(Path.Combine(root, pose + ".png"), png.ToArray())

              let pack = fixture.Load()
              Expect.equal pack.NaturalBounds (SKRect(5.f, 5.f, 27.f, 44.f)) "natural bounds in manifest coordinates"
              Expect.isLessThanOrEqual pack.HeadBounds.Top 3.f "includes higher pose"
              Expect.isGreaterThan pack.HeadBounds.Right 29.f "rotated face with margin"
              use renderer = new CompanionRenderer()

              for columns, rows in [ 160, 40; 100, 30; 80, 40; 50, 40; 30, 14 ] do
                  let req =
                      { renderRequest pack with
                          Columns = columns
                          Rows = rows
                          CellPixelWidth = 8
                          CellPixelHeight = 16
                          FaceKey = "missing" }

                  let w, h =
                      float32 (columns * req.CellPixelWidth), float32 (rows * req.CellPixelHeight)

                  let placement = CompanionRenderer.placement pack w h
                  let scale = placement.Width / float32 pack.Canvas.Width

                  let projected =
                      SKRect(
                          placement.Left + pack.HeadBounds.Left * scale,
                          placement.Top + pack.HeadBounds.Top * scale,
                          placement.Left + pack.HeadBounds.Right * scale,
                          placement.Top + pack.HeadBounds.Bottom * scale
                      )

                  Expect.isTrue
                      (SKRect(-0.001f, -0.001f, w + 0.001f, h + 0.001f).Contains projected)
                      "entire rotated face and all pose hair fit"

                  let natural = renderer.Render req
                  let proud = renderer.Render { req with Pose = PoseSlot.Proud }
                  let cells = cellBuffer proud

                  let masks =
                      GlyphCatalog.glyphs ()
                      |> Array.map (fun g -> g.Codepoint, g.Coverage)
                      |> Map.ofArray

                  let isHair =
                      function
                      | Rgb(r, g, b) -> r >= 210uy && g <= 45uy && b <= 40uy
                      | _ -> false

                  let red =
                      [ for y in 0 .. rows - 1 do
                            for x in 0 .. columns - 1 do
                                let cell = cells[x, y]
                                let fg, bg = isHair cell.Style.Foreground, isHair cell.Style.Background

                                if fg || bg then
                                    let mask = masks[Char.ConvertToUtf32(cell.Text, 0)]

                                    for i = 0 to 127 do
                                        if (if mask[i] >= 128uy then fg else bg) then
                                            yield x * 8 + i % 8, y * 16 + i / 8 ]

                  Expect.isNonEmpty red "hair visible"
                  let xs, ys = List.unzip red
                  let hairWidth = float32 (List.max xs - List.min xs + 1) / 8.f
                  let hairHeight = float32 (List.max ys - List.min ys + 1) / 16.f
                  Expect.isLessThanOrEqual (abs (hairWidth - 14.f * scale / 8.f)) 1.5f "unclipped projected hair width"

                  Expect.isLessThanOrEqual
                      (abs (hairHeight - 7.f * scale / 16.f))
                      1.5f
                      "unclipped projected hair height"

                  Expect.isLessThanOrEqual (List.min ys / 16) 2 "head near top"
                  Expect.isGreaterThan (List.min xs / 8) 0 "left hair edge inside viewport"
                  Expect.isLessThan (List.max xs / 8) (columns - 1) "right hair edge inside viewport"
                  let center = columns / 2
                  Expect.equal (let struct (m, _) = proud.Hit(center, rows - 1) in m) 0 "torso reaches last row"

                  for y in rows / 2 .. rows - 1 do
                      for x in 0 .. columns - 1 do
                          let struct (hit, _) = proud.Hit(x, y)
                          Expect.equal (natural.Hit(x, y)) (proud.Hit(x, y)) "pose change leaves torso fixed"

                          let cell = cells[x, y]
                          let backdrop = Rgb(18uy, 22uy, 31uy)

                          let visible =
                              cell.Style.Background <> backdrop
                              || (cell.Text <> " " && cell.Style.Foreground <> backdrop)

                          Expect.equal
                              (hit >= 0)
                              visible
                              "picking aligns with character color even when the glyph is Space"

          testCase "off-column wings leave the protected head fixed and the portrait fills the height"
          <| fun () ->
              use fixture = new PackFixture()
              let pack = wingedPortrait fixture
              Expect.equal pack.NaturalBounds (SKRect(5.f, 6.f, 27.f, 46.f)) "only Natural defines the body bounds"

              Expect.equal
                  pack.HeadBounds
                  (SKRect(6.4f, 6.f, 25.6f, 20.f))
                  "only opaque pixels in face columns lift Top"

              use renderer = new CompanionRenderer()

              let req =
                  { renderRequest pack with
                      Columns = 40
                      Rows = 40
                      CellPixelWidth = 8
                      CellPixelHeight = 16
                      FaceKey = "missing" }

              let placement = CompanionRenderer.placement pack 320.f 640.f
              let scale = placement.Width / float32 pack.Canvas.Width
              Expect.equal (pack.NaturalBounds.Height * scale) 640.f "portrait fills 100% of the viewport height"

              for pose in [ PoseSlot.Natural; PoseSlot.Proud ] do
                  let frame = renderer.Render { req with Pose = pose }

                  for row in [ 0; req.Rows - 1 ] do
                      let struct (hit, _) = frame.Hit(req.Columns / 2, row)
                      Expect.equal hit 0 "portrait reaches both the first and last row"

          testCase "a 20×40 vertical slit protects the head and bottom-aligns the torso across poses"
          <| fun () ->
              use fixture = new PackFixture()
              let pack = wingedPortrait fixture
              use renderer = new CompanionRenderer()

              let req =
                  { renderRequest pack with
                      Columns = 20
                      Rows = 40
                      CellPixelWidth = 8
                      CellPixelHeight = 16
                      FaceKey = "missing" }

              let w, h = 160.f, 640.f
              let placement = CompanionRenderer.placement pack w h
              let scale = placement.Width / float32 pack.Canvas.Width
              let head = pack.HeadBounds

              let projected =
                  SKRect(
                      placement.Left + head.Left * scale,
                      placement.Top + head.Top * scale,
                      placement.Left + head.Right * scale,
                      placement.Top + head.Bottom * scale
                  )

              Expect.isLessThan scale (h / pack.NaturalBounds.Height) "face width limits height fit"
              Expect.isTrue (SKRect(-0.001f, 0.f, w + 0.001f, h).Contains projected) "protected head is inside the slit"

              Expect.isLessThanOrEqual
                  (abs (placement.Top + pack.NaturalBounds.Bottom * scale - h))
                  0.001f
                  "bottom alignment"

              let natural = renderer.Render req
              let proud = renderer.Render { req with Pose = PoseSlot.Proud }
              let naturalCells, proudCells = cellBuffer natural, cellBuffer proud
              let center = req.Columns / 2
              let faceRow = int ((placement.Top + 10.f * scale) / float32 req.CellPixelHeight)

              Expect.notEqual
                  naturalCells[center, faceRow].Style.Foreground
                  proudCells[center, faceRow].Style.Foreground
                  "poses differ"

              // Bilinear sampling extends the support of the proud-only wings and faint tuft by half a texel.
              let addedArt =
                  [ SKRect(-0.5f, -0.5f, 6.5f, 4.5f)
                    SKRect(25.5f, -0.5f, 32.5f, 4.5f)
                    SKRect(13.5f, 1.5f, 18.5f, 4.5f) ]

              let mutable newHits = 0

              for row in 0 .. req.Rows - 1 do
                  for column in 0 .. req.Columns - 1 do
                      let left = (float32 (column * req.CellPixelWidth) - placement.Left) / scale
                      let top = (float32 (row * req.CellPixelHeight) - placement.Top) / scale
                      let right = left + float32 req.CellPixelWidth / scale
                      let bottom = top + float32 req.CellPixelHeight / scale

                      let canGainCoverage =
                          addedArt
                          |> List.exists (fun art ->
                              left < art.Right && right > art.Left && top < art.Bottom && bottom > art.Top)

                      let struct (oldHit, oldHeight) = natural.Hit(column, row)
                      let struct (newHit, newHeight) = proud.Hit(column, row)
                      Expect.equal newHeight oldHeight "pose changes leave the stage height fixed"

                      if oldHit <> newHit then
                          Expect.isTrue canGainCoverage $"only the added art changes coverage at %d{column},%d{row}"
                          Expect.equal (oldHit, newHit) (-1, 0) "faint new coverage is pickable"
                          newHits <- newHits + 1

              Expect.isGreaterThan newHits 0 "subthreshold pose details still contribute sampled coverage"
              let struct (hit, _) = proud.Hit(center, req.Rows - 1)
              Expect.equal hit 0 "the torso reaches the bottom row"
          testCase "face dissolve endpoints and intermediate remain distinct while body stays locked"
          <| fun () ->
              use fixture = new PackFixture()
              use renderer = new CompanionRenderer()

              let req =
                  { renderRequest (fixture.Load()) with
                      FaceKey = "weary_open"
                      PreviousFaceKey = Some "calm_open" }

              let start = renderer.Render { req with DissolveProgress = 0.f }
              let middle = renderer.Render { req with DissolveProgress = 0.5f }
              let finish = renderer.Render { req with DissolveProgress = 1.f }
              Expect.notEqual (cellStyles middle) (cellStyles start) "distinct intermediate"
              Expect.notEqual (cellStyles middle) (cellStyles finish) "distinct endpoint"
              let a, b = cellBuffer start, cellBuffer middle
              Expect.equal a[6, 4].Style b[6, 4].Style "body remains fixed"
          testCase "missing poses and face suffixes fall back gracefully"
          <| fun () ->
              use fixture = new PackFixture()
              use renderer = new CompanionRenderer()
              fixture.Manifest(manifest.Replace("\"cheerful\":\"green.png\"", "\"cheerful\":\"blue.png\""))
              let req = renderRequest (fixture.Load())
              let natural = renderer.Render req
              let fallback = renderer.Render { req with Pose = PoseSlot.Duty }
              Expect.isTrue (obj.ReferenceEquals(natural, fallback)) "resolved pose cache key"

              let cheerful = renderer.Render { req with FaceKey = "cheerful" } |> cellStyles

              let noFace =
                  renderer.Render
                      { req with
                          Pack = { req.Pack with Faces = Map.empty } }
                  |> cellStyles

              let missingSuffix =
                  renderer.Render
                      { req with
                          FaceKey = "cheerful_lip_small" }
                  |> cellStyles

              let unknownFace =
                  renderer.Render { req with FaceKey = "unknown_open" } |> cellStyles

              Expect.notEqual cheerful (cellStyles natural) "cheerful and calm faces are distinguishable"
              Expect.notEqual cheerful noFace "the cheerful face contributes to the rendered cells"
              Expect.equal missingSuffix cheerful "an unavailable suffix uses the base emotion face"
              Expect.equal unknownFace noFace "an unknown emotion leaves the natural pose art visible"
          testCase "LRU quantizes dissolve retains hot frames and disposes cleanly"
          <| fun () ->
              use fixture = new PackFixture()
              use renderer = new CompanionRenderer(maxCachedFrames = 2)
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
          testCase "frame LRU evicts by packed bytes and retains a single oversized frame"
          <| fun () ->
              use fixture = new PackFixture()

              let req =
                  { renderRequest (fixture.Load()) with
                      Columns = 12
                      Rows = 6
                      Mode = CellDisplay.Pixel }

              use renderer =
                  new CompanionRenderer(64, CompanionEncoder.packagedAtlas, maxCachedFrameBytes = 2880L)

              let first = renderer.Render req
              let second = { req with FaceKey = "weary_open" }
              renderer.Render second |> ignore
              Expect.equal renderer.CachedCount 2 "two 1440-byte frames fit exactly"
              renderer.Render req |> ignore
              renderer.Render { req with FaceKey = "cheerful" } |> ignore
              Expect.equal renderer.CachedCount 2 "byte budget evicts below the count limit"
              Expect.isTrue (obj.ReferenceEquals(first, renderer.Render req)) "the hot frame survives"
              renderer.Render second |> ignore
              Expect.equal renderer.CacheMisses 4L "the oldest frame was evicted"

              let oversized = { req with Columns = 25 }
              let large = renderer.Render oversized
              Expect.equal renderer.CachedCount 1 "the newest 3000-byte frame can exceed the budget on its own"
              Expect.isTrue (obj.ReferenceEquals(large, renderer.Render oversized)) "the oversized frame is reusable"
              renderer.Render req |> ignore
              Expect.equal renderer.CachedCount 1 "a newer frame replaces the oversized frame"
              renderer.Render second |> ignore
              Expect.equal renderer.CachedCount 2 "eviction releases the exact bytes"
          testCase "procedural emotes and supplied overlay toggle"
          <| fun () ->
              use fixture = new PackFixture()
              use renderer = new CompanionRenderer()

              let req = renderRequest (fixture.Load())

              let plain = renderer.Render req

              for emote in [ EmoteOverlay.Sweatdrop; EmoteOverlay.Sparkle; EmoteOverlay.SleepZzz ] do
                  let decorated = renderer.Render { req with Emote = emote }
                  Expect.notEqual (cellStyles decorated) (cellStyles plain) "visible cue"

                  let hidden =
                      renderer.Render
                          { req with
                              Emote = emote
                              EmotesEnabled = false }

                  Expect.equal (cellStyles hidden) (cellStyles plain) "emotes off"

              let pack =
                  { req.Pack with
                      Overlays = Map.ofList [ EmoteOverlay.Sparkle, Path.Combine(fixture.Root, "green.png") ] }

              Expect.notEqual
                  (renderer.Render
                      { req with
                          Pack = pack
                          Emote = EmoteOverlay.Sparkle }
                   |> cellStyles)
                  (cellStyles plain)
                  "pack overlay" ]

let private incrementalTests =
    testList
        "incremental frames"
        [ testCase "a different pack with the same asset revision invalidates dirty reuse"
          <| fun () ->
              use fixture = new PackFixture()
              use renderer = new CompanionRenderer()
              use cold = new CompanionRenderer()

              let request =
                  { renderRequest (fixture.Load()) with
                      Mode = CellDisplay.Pixel }

              let updated =
                  { request with
                      Pack =
                          { request.Pack with
                              Poses = request.Pack.Poses.Add(PoseSlot.Natural, Path.Combine(fixture.Root, "green.png")) } }

              let original = renderer.Render request |> cellStyles
              let rendered = renderer.Render updated |> cellStyles
              Expect.equal renderer.IncrementalFrames 0L "pack mismatch requires a cold encode"
              Expect.equal rendered (cold.Render updated |> cellStyles) "new pack matches a cold render"
              Expect.notEqual rendered original "the changed pose is drawn"

          for mode in CellDisplay.Ordered do
              for color in StageColor.Ordered do
                  testCase $"%A{mode} %A{color} matches cold encodes word for word"
                  <| fun () ->
                      use fixture = new PackFixture()

                      fixture.Manifest(
                          """{"schema_version":1,"id":"deepseek","display_name":"Whale","author":"Test Artist","license":"CC BY-NC-SA 4.0","license_file":"LICENSE.txt","model_match":["deepseek"],"canvas":{"width":288,"height":432},"face_rect":{"x":119,"y":67,"width":64,"height":48,"rotation_deg":31},"poses":{"natural":"pose.png"},"faces":{"natural":{"calm_open":"green.png","calm_blink":"blue.png","calm_lip_small":"lip.png","weary_open":"blue.png"}},"overlays":{"sparkle":"green.png"}}"""
                      )

                      writePng (Path.Combine(fixture.Root, "pose.png")) 288 432 (SKColor(220uy, 160uy, 100uy)) false
                      writePng (Path.Combine(fixture.Root, "lip.png")) 16 12 (SKColor(245uy, 70uy, 50uy, 191uy)) false
                      let pack = fixture.Load()

                      let words (image: TerminalFrame.Image) =
                          let data = Array.zeroCreate<uint32> (image.Width * image.Height * 5)
                          image.CopyWordsTo(data.AsSpan())
                          data

                      for columns, rows, cellWidth, cellHeight in [ 28, 38, 8, 16; 71, 12, 4, 8 ] do
                          use renderer = new CompanionRenderer(maxCachedFrames = 2)

                          let req =
                              { renderRequest pack with
                                  Columns = columns
                                  Rows = rows
                                  CellPixelWidth = cellWidth
                                  CellPixelHeight = cellHeight
                                  Mode = mode
                                  Color = color }

                          let original = renderer.Render req
                          let initialWords = words original

                          renderer.Render
                              { req with
                                  ForegroundColor = struct (50uy, 238uy, 179uy) }
                          |> ignore

                          let blink = { req with FaceKey = "calm_blink" }
                          let lip = { req with FaceKey = "calm_lip_small" }

                          let dissolve =
                              { req with
                                  FaceKey = "weary_open"
                                  PreviousFaceKey = Some "calm_open"
                                  DissolveProgress = 0.33f }

                          let decorated =
                              { dissolve with
                                  DissolveProgress = 0.67f
                                  Emote = EmoteOverlay.Sweatdrop }

                          let mutable previousWords = initialWords

                          for next in
                              [ blink
                                lip
                                dissolve
                                { dissolve with
                                    PreviousFaceKey = Some "calm_lip_small" }
                                decorated
                                { decorated with
                                    Emote = EmoteOverlay.Sparkle }
                                { decorated with
                                    Emote = EmoteOverlay.SleepZzz }
                                { decorated with EmotesEnabled = false } ] do
                              use cold = new CompanionRenderer()
                              let before = renderer.IncrementalFrames
                              let actual = renderer.Render next |> words
                              let expected = cold.Render next |> words

                              Expect.equal
                                  renderer.IncrementalFrames
                                  (before + 1L)
                                  "cache miss encodes only the dirty cells"

                              Expect.sequenceEqual actual expected "all five words per cell"

                              if next = blink || next = lip || next = dissolve then
                                  Expect.notEqual actual previousWords "the face update changes visible cells"

                              previousWords <- actual

                          Expect.sequenceEqual (words original) initialWords "the original image remains immutable" ]

let private edgeTests =
    testList
        "edges"
        [ for mode in CellDisplay.Ordered do
              testCase $"scrim preserves picking in %A{mode}"
              <| fun () ->
                  use fixture = new PackFixture()
                  use renderer = new CompanionRenderer()

                  let image =
                      renderer.Render
                          { renderRequest (fixture.Load()) with
                              Mode = mode }

                  let cells = cellBuffer image
                  let visible = image.Hit(6, 3)
                  let struct (material, _) = visible
                  Expect.equal material 0 "visible art is pickable"
                  cells.DimRect(0, 0, image.Width, image.Height, Rgb(0uy, 0uy, 0uy), 1.)
                  Expect.equal cells[0, 0].Style.Background (Rgb(0uy, 0uy, 0uy)) "scrim changes empty cell color"
                  let struct (material, _) = image.Hit(0, 0)
                  Expect.equal material -1 "scrim cannot make empty space pickable"
                  Expect.equal (image.Hit(6, 3)) visible "scrim preserves the visible cell's hit and height"
          testCase "transparent face dissolve preserves coverage"
          <| fun () ->
              use fixture = new PackFixture()
              writePng (Path.Combine(fixture.Root, "green.png")) 16 12 (SKColor(0uy, 255uy, 0uy, 128uy)) false
              writePng (Path.Combine(fixture.Root, "blue.png")) 16 12 (SKColor(0uy, 0uy, 255uy, 128uy)) false
              use renderer = new CompanionRenderer()

              let req =
                  { renderRequest (fixture.Load()) with
                      FaceKey = "weary_open"
                      PreviousFaceKey = Some "calm_open" }

              let middle = renderer.Render { req with DissolveProgress = 0.34f } |> cellBuffer

              match middle[6, 1].Style.Background with
              | Rgb(r, g, b) ->
                  Expect.isTrue
                      (g > 50uy && b > 40uy && r > 90uy)
                      "weighted translucent patches preserve underlying base"
              | color -> failtestf "Expected truecolor, got %A" color
          testCase "large cell pixels retain cell dimensions and corrupt assets are rejected"
          <| fun () ->
              use fixture = new PackFixture()
              let pack = fixture.Load()
              use renderer = new CompanionRenderer()

              let req =
                  { renderRequest pack with
                      Columns = 17
                      CellPixelWidth = 128 }

              let image = renderer.Render req
              Expect.equal (image.Width, image.Height) (17, 6) "terminal dimensions"
              Expect.isNone image.GraphicsPayload "large cells still use text"

              Expect.throwsT<ArgumentException>
                  (fun () ->
                      renderer.Render
                          { req with
                              DissolveProgress = Single.NaN }
                      |> ignore)
                  "nonfinite dissolve"

              File.WriteAllBytes(Path.Combine(fixture.Root, "pose.png"), [| 1uy |])
              use fresh = new CompanionRenderer()

              Expect.throwsT<InvalidDataException>
                  (fun () -> fresh.Render(renderRequest pack) |> ignore)
                  "corrupt image refusal"
          testCase "inactivity click wakes without requiring upstream idle reset"
          <| fun () ->
              let asleep = { input with InactivitySeconds = 301. }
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
          testCase "a second click extends the proud beat"
          <| fun () ->
              let click = { input with ClickRevision = 1 }
              let _, state = AvatarDirector.step click AvatarDirector.initial
              let again, next = at 1. { click with ClickRevision = 2 } state
              Expect.equal again.Pose PoseSlot.Proud "second poke celebrates"
              Expect.equal again.TransitionStartedAt 1. "PMX action retriggers on the second poke"
              let extended, _ = at 2.5 { click with ClickRevision = 2 } next
              Expect.equal extended.Pose PoseSlot.Proud "second poke extends the first beat"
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
          testCase "blinks articulate without blending pose bases"
          <| fun () ->
              let _, state =
                  AvatarDirector.step { input with NowSeconds = 3.79 } AvatarDirector.initial

              let error = { input with HasError = true }
              let startled, state = at 3.80 error state
              Expect.equal (AvatarDirector.faceDissolve 3.80 startled) (1.f, None) "pose change cuts"
              let blinking, _ = at 3.86 error state
              Expect.equal blinking.Blink BlinkPhase.Closed "eyelids still articulate"
              Expect.equal blinking.Pose startled.Pose "body stays fixed"
              Expect.equal blinking.TransitionStartedAt 3.80 "blink preserves the PMX pose beat"
              Expect.isNone blinking.PreviousFaceKey "blink cuts" ]

[<Tests>]
let tests =
    testList
        "milestone five avatar"
        [ testList
              "unit"
              [ directorTests
                packTests
                pmxTests
                encoderAlgorithmTests
                rendererTests
                incrementalTests
                edgeTests
                interruptionTests ] ]
