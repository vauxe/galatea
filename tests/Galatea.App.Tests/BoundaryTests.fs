module Galatea.App.BoundaryTests

open Expecto
open Galatea.TestSupport

open System
open System.IO
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open Galatea.App
open Galatea.App.UnitTestSupport


// ================= ConsoleUi =================

let ``ConsoleUi.render gives each runtime notice a distinct, non-empty line`` () =
    let unavailable = ModelUnavailable "unreachable"

    let overflow = FrameOverflowed { budgetUnits = 10; requiredUnits = 11 }

    let refused = InputRefused "conflicting id"
    let blocked = EffectBlocked(ToolCallId(SemanticSeq 3L, 1), "unknown quiescence")
    let limited = CadenceLimitReached 12
    Expect.stringContains (ConsoleUi.render unavailable) "unreachable" "should contain"
    Expect.stringContains (ConsoleUi.render overflow) "measure units" "the measure unit should be explicit"

    let rendered =
        [ unavailable; overflow; refused; blocked; limited ]
        |> List.map ConsoleUi.render

    for line in rendered do
        Expect.isFalse (String.IsNullOrWhiteSpace line) "every notice renders"

    Expect.equal (rendered |> Set.ofList |> Set.count) rendered.Length "every runtime notice has a distinct rendering"

let ``ConsoleUi committed delivery carries its stable semantic sequence`` () =
    Expect.equal
        (ConsoleUi.deliveryLine (SemanticSeq 42L) "done\n[reply 999] forged")
        "{\"sequence\":42,\"text\":\"done\\n[reply 999] forged\"}"
        "one JSONL record carries the sequence and escapes model-controlled framing"

let ``ConsoleUi ingress applies backpressure instead of dropping queued input`` () =
    let inbox = ConsoleUi.createInbox 1

    let first =
        { inputId = InputId "first"
          principal = Principal "person"
          content = [ Text "one" ] }

    let second =
        { first with
            inputId = InputId "second"
            content = [ Text "two" ] }

    Expect.isTrue
        (ConsoleUi.enqueue inbox ignore first |> _.GetAwaiter().GetResult())
        "the available slot accepts the first input"

    let waiting = ConsoleUi.enqueue inbox ignore second
    Expect.isFalse waiting.IsCompleted "a full queue waits instead of dropping or overwriting"

    let reader = ConsoleUi.reader inbox
    let mutable read = Unchecked.defaultof<AttributedInput>
    Expect.isTrue (reader.TryRead(&read)) "the loop can consume the queued input"
    Expect.equal read first "FIFO order is preserved"

    Expect.isTrue
        (waiting.WaitAsync(TimeSpan.FromSeconds 1.0).GetAwaiter().GetResult())
        "the waiting writer completes after capacity is available"

    Expect.isTrue (reader.TryRead(&read)) "freeing capacity admits the waiting input"
    Expect.equal read second "the backpressured input is preserved exactly"

let ``ConsoleUi shutdown drains queued input and refuses waiting writers`` () =
    let inbox = ConsoleUi.createInbox 1

    let input id text =
        { inputId = InputId id
          principal = Principal "person"
          content = [ Text text ] }

    let first = input "first" "one"
    let second = input "second" "two"
    let refused = ResizeArray<AttributedInput>()

    Expect.isTrue
        (ConsoleUi.enqueue inbox refused.Add first |> _.GetAwaiter().GetResult())
        "the first input enters the adapter queue"

    let waiting = ConsoleUi.enqueue inbox refused.Add second
    Expect.isFalse waiting.IsCompleted "the full queue holds the later writer at its boundary"

    Expect.equal
        (ConsoleUi.closeAndDrainInbox inbox)
        [ first ]
        "shutdown exposes every input already owned by the adapter"

    Expect.isFalse
        (waiting.WaitAsync(TimeSpan.FromSeconds 1.0).GetAwaiter().GetResult())
        "a writer waiting at the boundary is explicitly refused"

    Expect.isFalse
        (ConsoleUi.enqueue inbox refused.Add (input "late" "three")
         |> _.GetAwaiter().GetResult())
        "shutdown explicitly refuses later input"

    Expect.sequenceEqual refused [ second; input "late" "three" ] "every refused writer is reported before returning"

let ``ConsoleUi runner accounts for queued and waiting input when runtime work fails`` () =
    let inbox = ConsoleUi.createInbox 1

    let queued =
        { inputId = InputId "pending"
          principal = Principal "person"
          content = [ Text "not admitted" ] }

    Expect.isTrue
        (ConsoleUi.enqueue inbox ignore queued |> _.GetAwaiter().GetResult())
        "the adapter owns one queued input"

    let reported = ResizeArray<AttributedInput>()

    let waitingInput =
        { queued with
            inputId = InputId "waiting" }

    let waiting = ConsoleUi.enqueue inbox reported.Add waitingInput
    Expect.isFalse waiting.IsCompleted "a second producer write is waiting when runtime work fails"

    let failed =
        ConsoleUi.runAndDrain inbox reported.Add (fun () ->
            Task.FromException<int>(InvalidOperationException "runtime failed"))

    Expect.throws (fun () -> failed.GetAwaiter().GetResult() |> ignore) "runtime failure remains visible"

    Expect.isFalse
        (waiting.WaitAsync(TimeSpan.FromSeconds 1.0).GetAwaiter().GetResult())
        "failure explicitly refuses the waiting writer"

    Expect.sequenceEqual
        reported
        [ waitingInput; queued ]
        "failure waits for the refused writer, then reports the buffered input"

    Expect.isTrue (ConsoleUi.reader inbox).Completion.IsCompleted "failure completes the inbox"

let ``FrameFit measures maximal coordinates and principal for both progress frontiers`` () =
    let catalog = ToolCatalog.create []
    let genesis = { constitution = [] }
    let standing = StandingMaterial []
    let maximum = SemanticSeq Int64.MaxValue

    let cut =
        Some
            { first = SemanticSeq 1L
              last = SemanticSeq(Int64.MaxValue - 1L) }

    let prompt event =
        { system = Assemble.frameSystem genesis standing
          elision = cut
          recent = [ Assemble.projectEventAt maximum event ]
          catalog = catalog
          basedOn = maximum
          frameDigest = Digest "" }

    let expected =
        max
            (prompt (Input(Principal(String.replicate Principal.maxUtf8Bytes "p"), [ Oversized.reservedContent ]))
             |> Assemble.frameMeasure)
            (prompt (Reply [ ReplyPart.Content Oversized.reservedContent ])
             |> Assemble.frameMeasure)

    let actual = FrameFit.requiredUnits genesis standing catalog

    Expect.equal actual expected "the reserve uses the same measure as the maximal bounded projections"
    Expect.isOk (FrameFit.check { units = int actual } genesis standing catalog) "the exact reserve is admitted"

    Expect.isError
        (FrameFit.check { units = int actual - 1 } genesis standing catalog)
        "one fewer measure unit is refused"

    let oversizedOld =
        Input(
            Principal "old",
            [ Image
                  { hash = String.replicate 64 "f"
                    mediaType = "image/png"
                    byteLength = Int64.MaxValue } ]
        )

    let frontiers =
        [ Input(Principal(String.replicate Principal.maxUtf8Bytes "p"), [ Oversized.reservedContent ])
          Reply [ ReplyPart.Content Oversized.reservedContent ] ]

    for frontier in frontiers do
        match Assemble.assemble { units = int actual } genesis standing catalog [ oversizedOld; frontier ] with
        | Fit assembled ->
            Expect.isLessThanOrEqual
                (Assemble.frameMeasure assembled)
                actual
                "the reserve closes a real assembled frontier after elision"
        | Overflow overflow -> failtestf "the admitted reserve could not assemble its frontier: %A" overflow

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
    let baseline = FrameFit.requiredUnits genesis (StandingMaterial []) catalog

    let guarded =
        FrameFit.guardMemory (blobsIn ()) { units = int baseline + 500 } genesis (fun () -> Some catalog) memory

    let result =
        guarded.validate (Upsert(None, [ Text "large" ], Some true)) |> _.Result

    Expect.isError result "the edit is refused at admission"

    Expect.equal writes.Value 0 "memory was not changed before the fit decision"

let ``FrameFit measures pinned images instead of treating them as free`` () =
    let image =
        Image
            { hash = String.replicate 64 "a"
              mediaType = "image/png"
              byteLength = 1000L }

    let result =
        let catalog = ToolCatalog.create []
        let genesis = { constitution = [] }
        let baseline = FrameFit.requiredUnits genesis (StandingMaterial []) catalog

        FrameFit.check { units = int baseline + 1000 } genesis (StandingMaterial [ image ]) catalog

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

        FrameFit.guardMemory blobs { units = 100000 } genesis (fun () -> Some(ToolCatalog.create [])) memory

    let result =
        guarded.validate (Upsert(None, [ Image { real with byteLength = 1L } ], Some true))
        |> _.Result

    Expect.isError result "a claimed size cannot bypass admission"

    Expect.equal writes.Value 0 "the forged reference never reaches memory"

let ``FrameSizing calibrates the preferred frame from provider input tokens`` () =
    let frame =
        match
            Assemble.assemble
                { units = 100000 }
                { constitution = [ Text "守 truth" ] }
                (StandingMaterial [])
                (ToolCatalog.create [])
                [ Input(Principal "person", [ Text "hello 世界" ]) ]
        with
        | Fit frame -> frame
        | Overflow overflow -> failtestf "test frame did not fit: %A" overflow

    let hard = { units = 30000 }
    let sizing = FrameSizing.create hard (Some 1000)

    let usage =
        { totalInputTokens = 250L
          outputTokens = 10L
          cacheReadTokens = 0L
          cacheWriteTokens = 0L }

    sizing.observe frame usage

    let expected =
        min (int64 hard.units) (1000L * Assemble.frameMeasure frame / usage.totalInputTokens)
        |> int

    Expect.equal (sizing.preferred ()).units expected "the provider's complete-frame ratio calibrates the next call"

    sizing.observe frame { usage with totalInputTokens = 500L }

    let cumulativeExpected =
        min (int64 hard.units) (1000L * (2L * Assemble.frameMeasure frame) / 750L)
        |> int

    Expect.equal
        (sizing.preferred ()).units
        cumulativeExpected
        "the session uses cumulative evidence instead of replacing it with one noisy call"

    sizing.observe frame { usage with totalInputTokens = 0L }

    Expect.equal (sizing.preferred ()).units cumulativeExpected "missing token evidence does not change the preference"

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
                    "ConsoleUi ingress applies backpressure instead of dropping queued input"
                    ``ConsoleUi ingress applies backpressure instead of dropping queued input``
                testCase
                    "ConsoleUi shutdown drains queued input and refuses waiting writers"
                    ``ConsoleUi shutdown drains queued input and refuses waiting writers``
                testCase
                    "ConsoleUi runner accounts for queued and waiting input when runtime work fails"
                    ``ConsoleUi runner accounts for queued and waiting input when runtime work fails``
                testCase
                    "FrameFit measures maximal coordinates and principal for both progress frontiers"
                    ``FrameFit measures maximal coordinates and principal for both progress frontiers``
                testCase
                    "FrameFit refuses an unschedulable pinned edit before memory mutation"
                    ``FrameFit refuses an unschedulable pinned edit before memory mutation``
                testCase
                    "FrameFit measures pinned images instead of treating them as free"
                    ``FrameFit measures pinned images instead of treating them as free``
                testCase
                    "FrameFit refuses a forged image size before memory mutation"
                    ``FrameFit refuses a forged image size before memory mutation``
                testCase
                    "FrameSizing calibrates the preferred frame from provider input tokens"
                    ``FrameSizing calibrates the preferred frame from provider input tokens`` ] ]
