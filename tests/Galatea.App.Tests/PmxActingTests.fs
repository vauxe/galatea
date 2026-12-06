module Galatea.App.PmxActingTests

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
open Galatea.Avatar
open Galatea.Terminal


let private morphModel =
    {
        Name = "synthetic"
        SourceSha256 = None
        Vertices = [||]
        Indices = [||]
        Textures = [||]
        Materials = [||]
        Bones = [| Bone.simple "両目" Vector3.Zero -1 |]
        Morphs = [| for name in [ "困る"; "照れ"; "なごみ"; "まばたき"; "にこり" ] -> Morph.vertex name [||] |]
        RigidBodies = [||]
        Joints = [||]
        Height = 1.f
    }

let private request state =
    {
        State = state
        Columns = 8
        Rows = 6
        CellPixelWidth = 4
        CellPixelHeight = 8
        Scrims = []
        Animating = true
        MotionActive = false
        InputChangedAt = 0L
    }

let private pmxTests =
    testList
        "PMX"
        [
            testCase "troubled never blushes even directly after shy"
            <| fun () ->
                let evaluator = Animator.Evaluator morphModel

                evaluator.Evaluate
                    { Scene.initial with
                        Expression = Expression.Shy
                    }
                |> ignore

                let pose =
                    evaluator.Evaluate
                        { Scene.initial with
                            Time = 0.05
                            Expression = Expression.Troubled
                        }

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
            testCase "runtime morph slots preserve expression weights, VMD tracks and group targets"
            <| fun () ->
                let source =
                    { morphModel with
                        Bones = [| Bone.simple "root" Vector3.Zero -1 |]
                        Morphs =
                            [|
                                Morph.vertex "困る" [| struct (0, Vector3.UnitX) |]
                                {
                                    Name = "material"
                                    Data =
                                        MorphData.Material
                                            [|
                                                {
                                                    Material = 0
                                                    IsAdditive = true
                                                    Diffuse = Vector4.One
                                                    Specular = Vector3.Zero
                                                    Shininess = 0.f
                                                    Ambient = Vector3.Zero
                                                    EdgeColor = Vector4.Zero
                                                    EdgeSize = 0.f
                                                    TextureTint = Vector4.Zero
                                                }
                                            |]
                                }
                                {
                                    Name = "uv"
                                    Data = MorphData.Uv [| struct (0, Vector2.UnitY) |]
                                }
                                {
                                    Name = "move"
                                    Data =
                                        MorphData.Bone
                                            [|
                                                {
                                                    Bone = 0
                                                    Translation = Vector3.UnitX * 4.f
                                                    Rotation = Quaternion.Identity
                                                }
                                            |]
                                }
                                {
                                    Name = "group"
                                    Data =
                                        MorphData.Group
                                            [|
                                                struct (0, 0.5f)
                                                struct (1, 0.25f)
                                                struct (2, 0.75f)
                                                struct (3, 0.5f)
                                            |]
                                }
                            |]
                    }

                let rig = RuntimeRig.ofModel source

                let names morphs =
                    Array.map (fun (morph: Morph) -> morph.Name) morphs

                Expect.equal (names rig.Morphs) (names source.Morphs) "names and slots"
                Expect.isEmpty (Morph.vertices rig.Morphs[0]) "vertex offsets are upload data"
                Expect.isEmpty (Morph.uvs rig.Morphs[2]) "UV offsets are upload data"

                for slot in [ 1; 3; 4 ] do
                    Expect.equal rig.Morphs[slot] source.Morphs[slot] "material, bone and group offsets stay in place"

                let clip: Vmd.Clip =
                    {
                        ModelName = source.Name
                        MaxFrame = 30
                        BoneTracks = [||]
                        MorphTracks =
                            [|
                                {
                                    Morph = 2
                                    Keys = [| { Frame = 0; Weight = 0.125f } |]
                                }
                                {
                                    Morph = 4
                                    Keys = [| { Frame = 0; Weight = 0.f }; { Frame = 30; Weight = 1.f } |]
                                }
                            |]
                    }

                let pose =
                    Animator.Evaluator(source, vmd = clip).Evaluate
                        { Scene.initial with
                            Time = 0.5
                            Expression = Expression.Troubled
                        }

                Expect.equal pose.MorphWeights [| 0.9f; 0.125f; 0.5f; 0.25f; 0.5f |] "weights at original GPU slots"
                Expect.equal pose.Matrices [| Matrix4x4.CreateTranslation Vector3.UnitX |] "group-driven bone transform"
            testCase "gaze and morph damping snaps first reset and discontinuous frames"
            <| fun () ->
                let evaluator = Animator.Evaluator morphModel

                let target =
                    { Scene.initial with
                        Expression = Expression.Troubled
                        Gaze = Vector2(1.f, 1.f)
                    }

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
                [
                    for secondary in [ false; true ] do
                        testCase (
                            if secondary then
                                "with secondary motion"
                            else
                                "primary only"
                        )
                        <| fun () ->
                            let model =
                                { morphModel with
                                    Bones = [| morphModel.Bones[0]; Bone.simple "spring" Vector3.Zero 0 |]
                                }

                            let profile: SecondaryMotion.Profile =
                                {
                                    Springs =
                                        [|
                                            {
                                                Bone = 1
                                                Tip = Vector3.UnitY
                                                Stiffness = 4.f
                                                Damping = 3.f
                                                Gravity = Vector3(0.f, -2.f, 0.f)
                                                Radius = 0.04f
                                                MaxAngle = 0.6f
                                            }
                                        |]
                                    Colliders = [||]
                                    ExplicitJson = false
                                }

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
                                    Gaze = Vector2.One
                                }

                            let damped = evaluator.Evaluate target
                            let weight = damped.MorphWeights[0]
                            let gaze = damped.Matrices[0]
                            Expect.isGreaterThan weight 0.f "morph moves toward target"
                            Expect.isLessThan weight 0.65f "morph remains damped"
                            let repeated = evaluator.Evaluate target
                            Expect.equal repeated.MorphWeights[0] weight "zero time preserves exact morph weight"
                            Expect.equal repeated.Matrices[0] gaze "zero time preserves exact gaze"
                            let advanced = evaluator.Evaluate { target with Time = 0.2 }
                            Expect.isGreaterThan advanced.MorphWeights[0] weight "positive elapsed time resumes damping"
                ]

            testCase "worker round trips fatigue, Pixel, color, and the stage palette"
            <| fun () ->
                let state =
                    { Scene.initial with
                        Expression = Expression.Troubled
                        Fatigue = 0.73f
                        Mode = AvatarRenderMode.Cell CellDisplay.Pixel
                        Color = StageColor.Mono
                        BackdropColor = 0xf9f0e6u
                        ForegroundColor = 0x10181bu
                    }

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
                        Animating = false
                    }

                let current =
                    { completed with
                        State =
                            { completed.State with
                                Fatigue = 0.50001f
                            }
                    }

                Expect.isTrue (FrameAcceptance.accepts current completed) "continuous updates cannot starve completion"

                for state in
                    [
                        { current.State with
                            Expression = Expression.Troubled
                        }
                        { current.State with
                            Action = Action.Wave
                        }
                        { current.State with
                            Presence = AvatarPresence.Sleeping
                        }
                        { current.State with
                            Mode = (AvatarRenderMode.Cell CellDisplay.Braille)
                        }
                        { current.State with
                            Color = StageColor.Mono
                        }
                        { current.State with
                            BackdropColor = 0xf9f0e6u
                        }
                        { current.State with
                            ForegroundColor = 0x10181bu
                        }
                        { current.State with
                            Composition = Composition.Close
                        }
                    ] do
                    Expect.isFalse
                        (FrameAcceptance.accepts { current with State = state } completed)
                        "discrete intent mismatch"
        ]


let tests = testList "PMX acting/unit" [ pmxTests ]
