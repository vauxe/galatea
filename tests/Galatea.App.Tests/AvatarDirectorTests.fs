module Galatea.App.AvatarDirectorTests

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


let private input =
    {
        NowSeconds = 0.
        Connected = true
        HasError = false
        HasDestructiveConfirm = false
        HasQuestion = false
        HasSetupPrompt = false
        SetupCue = None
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
        InactivitySleepSeconds = 300.
    }

let private first observation =
    AvatarDirector.step observation AvatarDirector.initial |> fst

let private at time observation state =
    AvatarDirector.step { observation with NowSeconds = time } state

let private acting pose emotion gaze (output: DirectorOutput) =
    Expect.equal (output.Pose, output.Emotion, output.Gaze) (pose, emotion, gaze) "semantic acting channels"

let private directorTests =
    testList
        "director"
        [
            testCase "semantic key parsers cover every slot emotion and overlay"
            <| fun () ->
                for slot in
                    [
                        PoseSlot.Natural
                        PoseSlot.Ponder
                        PoseSlot.Duty
                        PoseSlot.Proud
                        PoseSlot.Fluster
                        PoseSlot.Doze
                    ] do
                    Expect.equal (PoseSlot.tryParse (PoseSlot.key slot)) (Some slot) "slot round trip"

                for emotion in
                    [
                        DirectorEmotion.Calm
                        DirectorEmotion.Cheerful
                        DirectorEmotion.Focused
                        DirectorEmotion.Thoughtful
                        DirectorEmotion.Curious
                        DirectorEmotion.Flustered
                        DirectorEmotion.Weary
                        DirectorEmotion.Sleepy
                    ] do
                    Expect.equal
                        (DirectorEmotion.tryParse (DirectorEmotion.key emotion))
                        (Some emotion)
                        "emotion round trip"

                for emote in
                    [
                        EmoteOverlay.NoEmote
                        EmoteOverlay.Sweatdrop
                        EmoteOverlay.Sparkle
                        EmoteOverlay.SleepZzz
                    ] do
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
                [
                    for pressure, pose, emotion, fatigue in
                        [
                            0.2f, PoseSlot.Natural, DirectorEmotion.Calm, 0.f
                            0.55f, PoseSlot.Natural, DirectorEmotion.Focused, 0.f
                            0.70f, PoseSlot.Natural, DirectorEmotion.Focused, 0.225f
                            0.85f, PoseSlot.Natural, DirectorEmotion.Weary, 0.45f
                            0.92f, PoseSlot.Fluster, DirectorEmotion.Weary, 0.75f
                            1.f, PoseSlot.Fluster, DirectorEmotion.Weary, 1.f
                        ] do
                        testCase (string pressure)
                        <| fun () ->
                            let output =
                                first
                                    { input with
                                        ContextPressure = pressure
                                    }

                            acting pose emotion DirectorGaze.Viewer output
                            Expect.isLessThan (abs (output.ContextFatigue - fatigue)) 0.00001f "continuous fatigue"

                            if pose = PoseSlot.Fluster then
                                Expect.equal output.Emote EmoteOverlay.Sweatdrop "overload cue"
                ]
            testCase "fatigue is continuous across every pressure boundary"
            <| fun () ->
                let fatigue pressure =
                    first
                        { input with
                            ContextPressure = pressure
                        }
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
                    [
                        Single.NaN, 0.f
                        Single.PositiveInfinity, 0.f
                        Single.NegativeInfinity, 0.f
                        -1.f, 0.f
                        2.f, 1.f
                    ] do
                    let output =
                        first
                            { input with
                                ContextPressure = pressure
                                NowSeconds = Double.NaN
                            }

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
                        StreamingChunkCount = 1
                    }

                let _, state = at 10.1 stream AvatarDirector.initial
                let quiet, state = at 0. stream state
                Expect.equal quiet.Lip LipStep.Closed "old chunk clock cleared"
                let fresh, _ = at 0.1 { stream with StreamingChunkCount = 2 } state
                Expect.equal fresh.Lip LipStep.Wide "new chunks articulate after rewind"

            testList
                "completion"
                [
                    for name, observation in
                        [
                            "duration",
                            { input with
                                CompletedTurnRevision = 1
                                LastTurnDurationSeconds = 3.
                            }
                            "tools",
                            { input with
                                CompletedTurnRevision = 1
                                LastTurnToolCount = 2
                            }
                            "compact",
                            { input with
                                CompactCompletedRevision = 1
                            }
                        ] do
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
                            Expect.equal settled.Emotion DirectorEmotion.Calm "settles immediately after beat"
                ]
            testCase "trivial turns stay quiet and revision pulses are consumed"
            <| fun () ->
                let trivial =
                    { input with
                        CompletedTurnRevision = 1
                        LastTurnDurationSeconds = 2.99
                        LastTurnToolCount = 1
                    }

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
                        InactivitySeconds = 299.75
                    }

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
                            CompactCompletedRevision = 1
                        }
                        state

                Expect.equal (completed.Pose, completed.Action) (PoseSlot.Doze, None) "completion keeps sleep"

                let working, _ = at 302. { asleep with IsThinking = true } state
                Expect.equal working.Pose PoseSlot.Ponder "model work wakes immediately"
            testCase "only in-app activity holds off idle sleep"
            <| fun () ->
                for work in
                    [
                        { input with IsRunningTool = true }
                        { input with IsThinking = true }
                        { input with IsStreaming = true }
                        { input with HasQuestion = true }
                        { input with HasSetupPrompt = true }
                        { input with HasError = true }
                        { input with
                            HasDestructiveConfirm = true
                        }
                        { input with IsTypingComposer = true }
                        { input with IsBrowsingPanel = true }
                    ] do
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
                        CacheAgeSeconds = Some 239.75
                    }

                let output, state = AvatarDirector.step early AvatarDirector.initial
                Expect.equal output.Emotion DirectorEmotion.Calm "before the cache deadline"
                Expect.equal (AvatarDirector.nextWakeup early state) (Some 240.) "exact warning deadline"

                let warn =
                    { input with
                        NowSeconds = 240.
                        CacheAgeSeconds = Some 240.
                    }

                for observation, gaze in
                    [
                        warn, DirectorGaze.Viewer
                        { warn with IsTypingComposer = true }, DirectorGaze.Composer
                        { warn with IsBrowsingPanel = true }, DirectorGaze.Workspace
                    ] do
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
                                CacheAgeSeconds = Some 300.
                            }
                            state

                    Expect.equal expired.Emotion DirectorEmotion.Calm "expiry takes effect without dwell"

                let cue, state = AvatarDirector.step warn state
                Expect.equal cue.Emotion DirectorEmotion.Sleepy "cue established"

                for interruption in
                    [
                        { warn with HasError = true }
                        { warn with
                            HasDestructiveConfirm = true
                        }
                        { warn with ClickRevision = 1 }
                        { warn with HasQuestion = true }
                        { warn with IsThinking = true }
                        { warn with IsRunningTool = true }
                        { warn with IsStreaming = true }
                        { warn with
                            CompactCompletedRevision = 1
                        }
                    ] do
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
                [
                    for name, observation, emotion in
                        [
                            "error", { input with HasError = true }, DirectorEmotion.Flustered
                            "disconnect", { input with Connected = false }, DirectorEmotion.Flustered
                            "confirm",
                            { input with
                                HasDestructiveConfirm = true
                            },
                            DirectorEmotion.Flustered
                            "click", { input with ClickRevision = 1 }, DirectorEmotion.Cheerful
                            "question", { input with HasQuestion = true }, DirectorEmotion.Curious
                            "stream", { input with IsStreaming = true }, DirectorEmotion.Cheerful
                        ] do
                        testCase name
                        <| fun () ->
                            let _, s = AvatarDirector.step input AvatarDirector.initial
                            let output, _ = at 0.05 observation s
                            Expect.equal output.Emotion emotion "urgent change bypasses dwell"
                ]
            testCase "gaze and PMX expression reflect observation semantics"
            <| fun () ->
                for observation, pose, emotion, gaze, vector in
                    [
                        { input with IsTypingComposer = true },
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
                            IsExploringWebOrMcp = true
                        },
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
                        Vector2(-0.16f, 0.14f)
                    ] do
                    let output = first observation
                    acting pose emotion gaze output
                    Expect.equal (AvatarDirector.toPmxDirective output).Gaze vector "PMX gaze"

                for observation in
                    [
                        { input with IsThinking = true }
                        { input with HasError = true }
                        { input with ContextPressure = 0.9f }
                    ] do
                    Expect.equal
                        (first observation |> AvatarDirector.toPmxDirective).Expression
                        Expression.Troubled
                        "non-blushing troubled expression"
            testCase "asymmetric blink and every fourth double blink are deterministic"
            <| fun () ->
                for time, phase in
                    [
                        3.79, BlinkPhase.Open
                        3.81, BlinkPhase.HalfClosed
                        3.86, BlinkPhase.Closed
                        3.97, BlinkPhase.HalfClosed
                        4.02, BlinkPhase.Open
                        12.86, BlinkPhase.HalfClosed
                        12.92, BlinkPhase.Closed
                        13.02, BlinkPhase.HalfClosed
                        4.5, BlinkPhase.Open
                    ] do
                    Expect.equal (first { input with NowSeconds = time }).Blink phase "physical blink arc"
            testCase "blink wakeups follow phase changes across single and double blink cycles"
            <| fun () ->
                let atTime time = first { input with NowSeconds = time }

                for start, transitions in
                    [
                        0.,
                        [
                            3.8, BlinkPhase.HalfClosed
                            3.85, BlinkPhase.Closed
                            3.96, BlinkPhase.HalfClosed
                            4.01, BlinkPhase.Open
                            8., BlinkPhase.HalfClosed
                        ]
                        12.59,
                        [
                            12.85, BlinkPhase.HalfClosed
                            12.90, BlinkPhase.Closed
                            13.01, BlinkPhase.HalfClosed
                            13.06, BlinkPhase.Open
                            16.40, BlinkPhase.HalfClosed
                            16.45, BlinkPhase.Closed
                            16.56, BlinkPhase.HalfClosed
                            16.61, BlinkPhase.Open
                            20.60, BlinkPhase.HalfClosed
                        ]
                    ] do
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
                            InactivitySeconds = 301.
                        }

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
                        PreviousFaceKey = Some "calm_open"
                    }

                Expect.equal (AvatarDirector.faceDissolve 0.06 output) (0.5f, Some "calm_open") "half dissolve"
                Expect.equal (AvatarDirector.faceDissolve 0.12 output) (1.f, None) "completed dissolve"

                Expect.equal
                    (AvatarDirector.faceDissolve
                        0.
                        { output with
                            Transition = TransitionCurve.SnappyCut
                        })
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
                Expect.equal question.Transition TransitionCurve.SnappyCut "question face is crisp"
        ]


let tests =
    testList
        "avatar director/unit"
        [
            directorTests
            testList
                "edges"
                [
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
                ]
            testList
                "urgent beats"
                [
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
                                StreamingChunkCount = 1
                            }

                        let _, state = AvatarDirector.step stream AvatarDirector.initial

                        for urgent in
                            [
                                { stream with HasError = true }
                                { stream with HasQuestion = true }
                                { stream with ClickRevision = 1 }
                            ] do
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
                        Expect.isNone blinking.PreviousFaceKey "blink cuts"
                ]
        ]
