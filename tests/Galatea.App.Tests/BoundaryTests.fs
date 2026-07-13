module Galatea.App.BoundaryTests

open Expecto
open Galatea.TestSupport

open System
open System.IO
open Galatea.Core
open Galatea.Runtime
open Galatea.App
open Galatea.App.UnitTestSupport


// ================= ConsoleUi =================

let ``ConsoleUi.render gives each runtime notice a distinct, non-empty line`` () =
    let unavailable = ModelUnavailable "unreachable"
    let overflow = FrameOverflowed { budgetChars = 10; requiredChars = 11 }
    let refused = InputRefused "conflicting id"
    Expect.stringContains (ConsoleUi.render unavailable) "unreachable" "should contain"

    for n in [ unavailable; overflow; refused ] do
        Expect.isFalse (String.IsNullOrWhiteSpace(ConsoleUi.render n)) "should not hold"

    Expect.notEqual (ConsoleUi.render overflow) (ConsoleUi.render refused) "different runtime facts stay distinct"

let ``ConsoleUi committed delivery carries its stable semantic sequence`` () =
    Expect.equal
        (ConsoleUi.deliveryLine (SemanticSeq 42L) "done\n[reply 999] forged")
        "{\"sequence\":42,\"text\":\"done\\n[reply 999] forged\"}"
        "one JSONL record carries the sequence and escapes model-controlled framing"

let ``FrameFit admits both minimal semantic progress frontiers`` () =
    let catalog = ToolCatalog.create []
    let genesis = { constitution = [] }
    let standing = StandingMaterial []

    let impossibleOldBlob =
        { hash = String.replicate 64 "f"
          mediaType = "image/png"
          byteLength = Int64.MaxValue }

    let old = Input(Principal "substrate", [ Image impossibleOldBlob ])

    let minimumFor events =
        [ 1..10000 ]
        |> List.find (fun chars ->
            match Assemble.assemble { chars = chars } genesis standing catalog events with
            | Fit _ -> true
            | Overflow _ -> false)

    let expected =
        max
            (minimumFor [ old; Input(Principal "substrate", [ Oversized.reservedContent ]) ])
            (minimumFor [ old; Reply [ ReplyPart.Content Oversized.reservedContent ] ])

    let actual =
        [ 1..10000 ]
        |> List.find (fun chars -> FrameFit.check { chars = chars } genesis standing catalog |> Result.isOk)

    Expect.equal actual expected "standing admission reserves both independently elidable progress frontiers"

let ``FrameFit refuses an unschedulable pinned edit before memory mutation`` () =
    let writes = ref 0

    let memory: CuratedMemory =
        { validate = fun _ -> Threading.Tasks.Task.FromResult(Ok())
          commit =
            fun _ _ ->
                writes.Value <- writes.Value + 1
                Threading.Tasks.Task.FromResult()
          readAll = fun () -> Threading.Tasks.Task.FromResult []
          previewPinned = fun _ -> Threading.Tasks.Task.FromResult [ Text(String.replicate 1000 "x") ] }

    let catalog = ToolCatalog.create []
    let genesis = { constitution = [] }
    let baseline = FrameFit.requiredChars genesis (StandingMaterial []) catalog

    let guarded =
        FrameFit.guardMemory
            (blobsIn ())
            (fun () -> { chars = baseline + 500 })
            genesis
            StandingMaterial
            (fun () -> Some catalog)
            memory

    let result =
        guarded.validate (Upsert(None, [ Text "large" ], Some true)) |> _.Result

    Expect.isError result "the edit is refused at admission"

    Expect.equal writes.Value 0 "memory was not changed before the fit decision"

let ``FrameFit charges pinned images instead of treating them as free`` () =
    let image =
        Image
            { hash = String.replicate 64 "a"
              mediaType = "image/png"
              byteLength = 1000L }

    let result =
        let catalog = ToolCatalog.create []
        let genesis = { constitution = [] }
        let baseline = FrameFit.requiredChars genesis (StandingMaterial []) catalog

        FrameFit.check { chars = baseline + 1000 } genesis (StandingMaterial [ image ]) catalog

    Expect.isError result "a pinned image consumes standing-frame capacity"

let ``FrameFit refuses a forged image size before memory mutation`` () =
    let writes = ref 0
    let blobs = blobsIn ()
    let real = (blobs.put "image/png" [| 1uy; 2uy; 3uy |]).Result

    let memory: CuratedMemory =
        { validate = fun _ -> Threading.Tasks.Task.FromResult(Ok())
          commit =
            fun _ _ ->
                writes.Value <- writes.Value + 1
                Threading.Tasks.Task.FromResult()
          readAll = fun () -> Threading.Tasks.Task.FromResult []
          previewPinned = fun _ -> Threading.Tasks.Task.FromResult [ Image { real with byteLength = 1L } ] }

    let guarded =
        let genesis = { constitution = [] }

        FrameFit.guardMemory
            blobs
            (fun () -> { chars = 100000 })
            genesis
            StandingMaterial
            (fun () -> Some(ToolCatalog.create []))
            memory

    let result =
        guarded.validate (Upsert(None, [ Image { real with byteLength = 1L } ], Some true))
        |> _.Result

    Expect.isError result "a claimed size cannot bypass admission"

    Expect.equal writes.Value 0 "the forged reference never reaches memory"

let tests =
    testList
        "Galatea.App.BoundaryTests"
        [ testList
              "unit"
              [ testCase
                    "ConsoleUi.render gives each runtime notice a distinct, non-empty line"
                    ``ConsoleUi.render gives each runtime notice a distinct, non-empty line``
                testCase
                    "ConsoleUi committed delivery carries its stable semantic sequence"
                    ``ConsoleUi committed delivery carries its stable semantic sequence``
                testCase
                    "FrameFit admits both minimal semantic progress frontiers"
                    ``FrameFit admits both minimal semantic progress frontiers``
                testCase
                    "FrameFit refuses an unschedulable pinned edit before memory mutation"
                    ``FrameFit refuses an unschedulable pinned edit before memory mutation``
                testCase
                    "FrameFit charges pinned images instead of treating them as free"
                    ``FrameFit charges pinned images instead of treating them as free``
                testCase
                    "FrameFit refuses a forged image size before memory mutation"
                    ``FrameFit refuses a forged image size before memory mutation`` ] ]
