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

    let guarded =
        FrameFit.guardMemory
            (blobsIn ())
            (fun () -> { chars = FrameFit.repairReserveChars + 500 })
            (fun pinned -> { constitution = []; pinned = pinned })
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
        FrameFit.check
            { chars = FrameFit.repairReserveChars + 1000 }
            { constitution = []
              pinned = [ image ] }
            (ToolCatalog.create [])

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
        FrameFit.guardMemory
            blobs
            (fun () -> { chars = 100000 })
            (fun pinned -> { constitution = []; pinned = pinned })
            (fun () -> Some(ToolCatalog.create []))
            memory

    let result =
        guarded.validate (Upsert(None, [ Image { real with byteLength = 1L } ], Some true))
        |> _.Result

    Expect.isError result "a claimed size cannot bypass admission"

    Expect.equal writes.Value 0 "the forged reference never reaches memory"

// ================= boundary: owner-trusted process execution =================

let ``Exec.run runs the program and returns its output`` () =
    let timeout = TimeSpan.FromSeconds 10.0

    match (Exec.run timeout "/bin/echo" [ "hello-world" ] "").Result with
    | Returned parts -> Expect.stringContains (Format.partsText parts) "hello-world" "should contain"
    | Refused e -> failwith ("expected output, got Refused: " + refusalText e)

let ``Exec.run times out into an honest error (no answer), never hangs`` () =
    // A timeout is no honest answer: it raises so an opened effect attempt can become Uncertain, never a fabricated
    // Refused/Returned and never a hang.
    let timeout = TimeSpan.FromMilliseconds 200.0

    let t = Exec.run timeout "/bin/sleep" [ "5" ] ""

    let ex =
        try
            t.Result |> ignore
            failtest "awaiting a timed-out run must error, never return"
        with :? AggregateException as e ->
            e

    Expect.isTrue
        (ex.InnerException :? TimeoutException)
        "the timeout must surface as a TimeoutException (no honest answer)"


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
                    "FrameFit refuses an unschedulable pinned edit before memory mutation"
                    ``FrameFit refuses an unschedulable pinned edit before memory mutation``
                testCase
                    "FrameFit charges pinned images instead of treating them as free"
                    ``FrameFit charges pinned images instead of treating them as free``
                testCase
                    "FrameFit refuses a forged image size before memory mutation"
                    ``FrameFit refuses a forged image size before memory mutation`` ]
          testList
              "integration"
              [ unixCase
                    "Exec.run runs the program and returns its output"
                    ``Exec.run runs the program and returns its output``
                unixCase
                    "Exec.run times out into an honest error (no answer), never hangs"
                    ``Exec.run times out into an honest error (no answer), never hangs`` ] ]
