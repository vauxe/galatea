module Galatea.Tests.ToolTests

open System
open System.Collections.Concurrent
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Tests.Fixtures

let private edit = call "edit"
let private success id _ _ = replied id
let private reader = tool "read" Parallel success
let private writer = tool "edit" Serial success
let private catalog = Map [ "read", reader; "edit", writer ]

let private batching =
    testList
        "unit.tools"
        [
            test "child tool visibility and fork redaction share the root-only names" {
                Expect.equal Galatea.Engine.Agents.rootOnly (Set.ofList [ "memory"; "ask_user" ]) "private tool names"
            }
            test "parallel runs preserve both sides of a serial barrier" {
                let requests = [ read "a"; read "b"; edit "c"; read "d"; read "e" ]

                Expect.equal
                    (Loop.sliceBatches true catalog requests)
                    [
                        Parallel, [ read "a"; read "b" ]
                        Serial, [ edit "c" ]
                        Parallel, [ read "d"; read "e" ]
                    ]
                    "order"

                Expect.equal
                    (Loop.sliceBatches false catalog requests)
                    (requests |> List.map (fun c -> Serial, [ c ]))
                    "serial only"

                Expect.isEmpty (Loop.sliceBatches true catalog []) "no batches"
            }
            test "unknown tools are serial barriers" {
                let unknown = call "unknown" "u"

                Expect.equal
                    (Loop.sliceBatches true catalog [ read "a"; unknown; edit "b"; read "c" ])
                    [
                        Parallel, [ read "a" ]
                        Serial, [ unknown ]
                        Serial, [ edit "b" ]
                        Parallel, [ read "c" ]
                    ]
                    "two barriers"
            }
            property "batching is lossless and parallel runs are maximal"
            <| fun (kinds: int list) ->
                let requests =
                    kinds
                    |> List.mapi (fun i k ->
                        let name =
                            if k < 0 then "read"
                            elif k = 0 then "unknown"
                            else "edit"

                        call name (string i))

                let batches = Loop.sliceBatches true catalog requests

                let valid =
                    function
                    | Serial, [ (c: ToolCall) ] -> c.name <> "read"
                    | Serial, _ -> false
                    | Parallel, items -> not items.IsEmpty && List.forall (fun (c: ToolCall) -> c.name = "read") items

                List.collect snd batches = requests
                && List.forall valid batches
                && (List.pairwise batches
                    |> List.forall (fun ((a, _), (b, _)) -> a = Serial || b = Serial))
            testTask "binding denies absent grants, decodes once and reports expected refusals" {
                let mutable decoded = 0

                let def =
                    {
                        spec =
                            {
                                name = "typed"
                                description = "typed"
                                schema = "schema"
                            }
                        concurrency = Serial
                        decode =
                            fun raw ->
                                decoded <- decoded + 1
                                if raw = "ok" then Ok 42 else Error "bad input"
                    }

                Expect.isNone (bind def None) "not granted"
                let bound = bind def (Some(fun id arg _ -> replied $"{id}-{arg}")) |> Option.get
                Expect.equal (toolSpec bound, toolConcurrency bound) (def.spec, Serial) "metadata"
                let! error = invokeTool bound "x" "invalid" CancellationToken.None

                Expect.equal
                    error
                    (ToolExecution.Replied
                        { output "bad input" with
                            isError = true
                        })
                    "decode refusal"

                let! ok = invokeTool bound "y" "ok" CancellationToken.None
                Expect.equal ok (ToolExecution.Replied(output "y-42")) "typed args"
                Expect.equal decoded 2 "one decode per invocation"
            }
            testTask "duplicate tool names fail before repair or inference" {
                let s = Scenario([ model (calls [ read "a" ]) ], [ final "done" ])

                try
                    let! _ = s.Run(tools = [ reader; tool "read" Serial success ])
                    failtest "expected duplicate tool rejection"
                with :? ArgumentException ->
                    Expect.isEmpty s.Events "no repair"
                    Expect.isEmpty s.Requests "no inference"
            }
            testTask "invalid tool turns fail before persistence and dispatch" {
                for turn in
                    [
                        calls []
                        TurnContent.ToolCalls [ TurnBlock.Content opaque ]
                        calls [ read "" ]
                        calls [ read "   " ]
                        calls [ read "x"; edit "x" ]
                    ] do
                    let s = Scenario([ input "start" ], [])
                    let infer _ _ _ = Task.FromResult(Ok(turn, Some usage))
                    let! outcome = s.Run({ s.Ports with infer = infer }, tools = [ reader; writer ])
                    expectFailed outcome
                    Expect.isEmpty s.Events "no invalid declaration"
                    Expect.isEmpty s.Lifecycle "no execution"
                    Expect.equal s.Spend [ usage ] "charge even invalid responses"
            }
            testTask "unknown tool errors are paired and visible to the next inference" {
                let turn = calls [ call "unknown" "u" ]
                let s = Scenario([ input "q" ], [ turn; final "ok" ])
                let! _ = s.Run()
                Expect.isTrue s.Results.Head.output.isError "error"

                Expect.equal
                    s.Lifecycle
                    [ ToolEvent.Started(call "unknown" "u"); ToolEvent.Finished s.Results.Head ]
                    "lifecycle"

                Expect.equal (List.last s.Requests[1].messages) (Message.ToolResults s.Results) "grouped"
            }
        ]

let private signal () =
    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

let private interruption externalCancel =
    task {
        use stop = new CancellationTokenSource()
        let trigger, release = signal (), signal ()
        let observedA, observedB, observedAsk = signal (), signal (), signal ()
        let started = ConcurrentQueue<string>()
        let batch = [ read "ok"; read "a"; read "b"; read "ask" ]
        let turn = calls (batch @ [ edit "c"; read "d"; read "e"; edit "f" ])
        let s = Scenario([ input "q" ], [ turn ])

        let invoke id _ (ct: CancellationToken) =
            task {
                started.Enqueue id

                if id = "ok" then
                    return ToolExecution.Replied(output "saved")
                elif id = "ask" && not externalCancel then
                    do! trigger.Task.WaitAsync timeout
                    return ToolExecution.NeedsUser "confirm?"
                else
                    let observed =
                        match id with
                        | "a" -> observedA
                        | "b" -> observedB
                        | "ask" -> observedAsk
                        | _ -> failtest "unexpected invocation"

                    use _registration = ct.Register(fun () -> observed.TrySetResult() |> ignore)
                    do! observed.Task.WaitAsync timeout
                    do! release.Task.WaitAsync timeout
                    ct.ThrowIfCancellationRequested()
                    return failtest "lost cancellation"
            }

        let running =
            s.Run(tools = [ tool "read" Parallel invoke; tool "edit" Serial invoke ], ct = stop.Token)

        try
            Expect.equal (List.ofSeq started) [ "ok"; "a"; "b"; "ask" ] "siblings overlap"
            Expect.equal s.Events [ model turn ] "intent precedes effects"

            if externalCancel then
                stop.Cancel()
            else
                trigger.SetResult()

            do! observedA.Task.WaitAsync timeout
            do! observedB.Task.WaitAsync timeout

            if externalCancel then
                do! observedAsk.Task.WaitAsync timeout

            Expect.isFalse running.IsCompleted "blocked until cleanup"
            Expect.equal s.Events [ model turn ] "no partial slice committed before join"
        finally
            release.TrySetResult() |> ignore

        let! outcome = running

        let expected =
            if externalCancel then
                Outcome.Cancelled
            else
                Outcome.NeedsUser "confirm?"

        Expect.equal outcome expected "stop reason"
        Expect.equal (List.ofSeq started) [ "ok"; "a"; "b"; "ask" ] "no later invocations"
        Expect.equal (List.map _.callId s.Results) [ "ok"; "a"; "b"; "ask"; "c"; "d"; "e"; "f" ] "every call in order"
        Expect.equal s.Results.Head.output (output "saved") "retain settled results"

        for r in s.Results.Tail do
            let prefix =
                match r.callId with
                | "a"
                | "b" -> "[Interrupted]"
                | "ask" -> if externalCancel then "[Interrupted]" else "[NeedsUser]"
                | _ -> "[Skipped]"

            Expect.isTrue (r.output.content.StartsWith(prefix, StringComparison.Ordinal)) "synthetic marker"

            Expect.equal
                r.output
                { output r.output.content with
                    isError = true
                }
                "no media or spill"

        Expect.isEmpty (History.repair (entries s.Events)) "fully paired before returning"
        Expect.equal (List.take batch.Length s.Lifecycle) (List.map ToolEvent.Started batch) "all started"
        Expect.equal s.Lifecycle.Length (2 * batch.Length) "no lifecycle for unstarted slices"

        for r in List.take batch.Length s.Results do
            Expect.contains s.Lifecycle (ToolEvent.Finished r) "started calls finish"
    }

let private dispatch =
    testList
        "unit.dispatch"
        [
            testCaseTask "NeedsUser cancels and joins parallel siblings before settling unstarted slices" (fun () ->
                interruption false)
            testCaseTask "external cancellation joins siblings and writes interrupted and skipped results" (fun () ->
                interruption true)
            testTask "unexpected tool failure cancels a running sibling and propagates the original exception" {
                let cancelled = signal ()
                let failure = InvalidOperationException "tool failed"
                let s = Scenario([ input "q" ], [ calls [ read "a"; read "b" ] ])

                let invoke id _ (ct: CancellationToken) =
                    task {
                        if id = "b" then
                            raise failure

                        use _registration = ct.Register(fun () -> cancelled.SetResult())
                        do! cancelled.Task.WaitAsync timeout
                        ct.ThrowIfCancellationRequested()
                        return failtest "expected cancellation"
                    }

                try
                    let! _ = s.Run(tools = [ tool "read" Parallel invoke ])
                    failtest "expected tool failure"
                with :? InvalidOperationException as ex ->
                    Expect.isTrue (obj.ReferenceEquals(ex, failure)) "original exception"
                    Expect.isTrue cancelled.Task.IsCompletedSuccessfully "sibling observed cancellation"
            }
            testTask "disabling parallel tools settles each call before starting the next" {
                let s = Scenario([ input "q" ], [ calls [ read "a"; read "b" ]; final "done" ])
                let! _ = s.Run(tools = [ reader ], allowParallel = false)

                Expect.equal
                    s.Lifecycle
                    [
                        ToolEvent.Started(read "a")
                        ToolEvent.Finished(result "a")
                        ToolEvent.Started(read "b")
                        ToolEvent.Finished(result "b")
                    ]
                    "serial dispatch"
            }
            testTask "parallel results commit in declaration order and serial slices see preceding effects" {
                let release = signal ()
                let invocations = ResizeArray<string * string>()

                let requests =
                    [ read "a"; { read "b" with args = "other" }; edit "c"; read "d"; read "e" ]

                let turn = calls requests
                let s = Scenario([ input "q" ], [ turn; final "done" ])

                let invoke id raw _ =
                    task {
                        invocations.Add(id, raw)
                        Expect.equal s.Events.Head (model turn) "intent durable"

                        if id = "a" then
                            do! release.Task.WaitAsync timeout

                        if id = "b" then
                            release.SetResult()

                        if id = "c" then
                            Expect.equal s.Results [ result "a"; result "b" ] "prior results"

                        if id = "d" || id = "e" then
                            Expect.equal (List.last s.Results) (result "c") "after edit"

                        return ToolExecution.Replied(output id)
                    }

                let! outcome =
                    s.Run(tools = [ tool "read" Parallel invoke; tool "edit" Serial invoke ])

                Expect.equal outcome (Outcome.Finished "done") "normal"

                Expect.equal
                    (List.ofSeq invocations)
                    (List.map (fun c -> c.id, c.args) requests)
                    "ids and raw arguments"

                Expect.equal s.Results (List.map (fun c -> result c.id) requests) "causal results"
                Expect.equal s.Lifecycle.Length (2 * requests.Length) "two events per call"

                Expect.equal
                    (List.last s.Requests[1].messages)
                    (Message.ToolResults s.Results)
                    "one result group across slices"
            }
            testTask "a synchronous serial NeedsUser skips all later effects" {
                let ask =
                    tool "edit" Serial (fun _ _ _ -> Task.FromResult(ToolExecution.NeedsUser "why"))

                let s = Scenario([ input "q" ], [ calls [ edit "a"; read "b" ] ])
                let! outcome = s.Run(tools = [ ask; reader ])
                Expect.equal outcome (Outcome.NeedsUser "why") "prompt"
                Expect.equal (List.map _.callId s.Results) [ "a"; "b" ] "paired"
                Expect.isTrue (s.Results |> List.forall _.output.isError) "errors"
                Expect.isFalse (List.contains (ToolEvent.Started(read "b")) s.Lifecycle) "unstarted"
            }
            testTask "three identical tool failures yield one strategy reset even if a fourth matches" {
                let failing =
                    tool "read" Parallel (fun _ _ _ ->
                        Task.FromResult(ToolExecution.Replied { output "error" with isError = true }))

                let s =
                    Scenario(
                        [ input "q" ],
                        [
                            for i in 1..4 do
                                calls [ read (string i) ]
                        ]
                        @ [ final "done" ]
                    )

                let! _ = s.Run(tools = [ failing ])
                Expect.equal s.Notices.Length 1 "one warning"
                Expect.stringContains s.Notices.Head "strategy" "strategy reset"

                Expect.equal
                    (List.last s.Requests[3].messages)
                    (Message.Prompt(Notice, s.Notices.Head, []))
                    "after third error"
            }
            testTask "changes to name, arguments, error message or success break the error streak" {
                let invoke id _ _ =
                    let text = if id = "different" then "other" else "error"

                    Task.FromResult(
                        ToolExecution.Replied
                            { output text with
                                isError = id <> "success"
                            }
                    )

                let requests =
                    [
                        read "a"
                        read "b"
                        edit "c"
                        read "d"
                        read "e"
                        { read "f" with args = "2" }
                        read "g"
                        read "h"
                        read "different"
                        read "i"
                        read "j"
                        read "success"
                        read "k"
                    ]

                let s = Scenario([ input "q" ], [ calls requests; final "done" ])
                let! _ = s.Run(tools = [ tool "read" Parallel invoke; tool "edit" Serial invoke ])
                Expect.isEmpty s.Notices "no false positives"
            }
        ]

let tests = testList "tools" [ batching; dispatch ]

let recovery =
    testList
        "integration.recovery"
        [
            testCaseTask "a lost result after a file write never repeats the write on reopen"
            <| fun () ->
                task {
                    let directory =
                        IO.Directory.CreateDirectory(
                            IO.Path.Combine(__SOURCE_DIRECTORY__, "../../artifacts/test-results")
                        )

                    let path = IO.Path.Combine(directory.FullName, IO.Path.GetRandomFileName())

                    use file =
                        new IO.FileStream(
                            path,
                            IO.FileMode.CreateNew,
                            IO.FileAccess.Write,
                            IO.FileShare.None,
                            4096,
                            IO.FileOptions.DeleteOnClose
                        )

                    let turn = calls [ edit "one" ]
                    let first = Scenario([ input "write" ], [ turn ])

                    let write =
                        tool "edit" Serial (fun id _ ct ->
                            task {
                                Expect.equal first.Events [ model turn ] "durable intent before write"
                                do! file.WriteAsync(ReadOnlyMemory<byte>([| 1uy |]), ct)
                                do! file.FlushAsync ct
                                return ToolExecution.Replied(output id)
                            })

                    let append event =
                        match event with
                        | Event.ToolResult _ -> Task.FromException<Entry>(IO.IOException "lost journal write")
                        | Event.ModelTurn _
                        | Event.Input _
                        | Event.Rewind _
                        | Event.Compaction _ -> first.Ports.append event

                    do!
                        Galatea.TestSupport.throwsTask<IO.IOException>
                            (fun () ->
                                task {
                                    let! _ = first.Run({ first.Ports with append = append }, tools = [ write ])
                                    return ()
                                })
                            "propagate failed append"

                    let log = input "write" :: first.Events
                    let reopened = Scenario(log, [ final "check" ])
                    reopened.Inbox.Add(User, "status", [])
                    let! outcome = reopened.Run(tools = [ write ])
                    Expect.equal outcome (Outcome.Finished "check") "recovery"
                    Expect.equal reopened.Events.Head (History.repair (entries log)).Head "repair before input"
                    let again = Scenario(log @ reopened.Events, [])
                    let! _ = again.Run(tools = [ write ])
                    Expect.isEmpty again.Events "idempotent"
                    Expect.equal file.Length 1L "only the first invocation wrote"
                }
        ]

let session =
    testList
        "e2e.core"
        [
            testTask "scripted tool turn, steer, compaction and fork preserve one transcript" {
                let turn = calls [ read "one"; read "two"; edit "three" ]
                let s = Scenario([], [ turn; final "done" ])
                s.Inbox.Add(User, "start", [])

                let steer =
                    tool "edit" Serial (fun id _ _ ->
                        s.Inbox.Add(User, "follow-up", [ media ])
                        replied id)

                let prefix = [ input "start"; model turn; reply "one"; reply "two"; reply "three" ]

                let summarize ctx _ _ =
                    Expect.equal ctx (Context.project "system" (entries prefix)) "paired prefix"
                    Task.FromResult(Ok("work finished", Some usage))

                let! outcome =
                    s.Run({ s.Ports with summarize = summarize }, threshold = 3L, tools = [ reader; steer ])

                Expect.equal outcome (Outcome.Finished "done") "response"
                let log = entries s.Events
                Expect.equal s.Requests[1].messages [ Message.Prompt(User, "follow-up", [ media ]) ] "steer retained"
                Expect.equal s.Requests[1].summary (Some "work finished") "summary"

                match History.forkEntries log (List.last log).seq with
                | Error msg -> failtest msg
                | Ok fork ->
                    Expect.isEmpty (History.repair fork) "settled"

                    Expect.equal
                        (Context.project "system" fork)
                        { s.Requests[1] with
                            messages =
                                s.Requests[1].messages
                                @ [ Message.Model [ TurnBlock.Content(ContentBlock.Text "done") ] ]
                        }
                        "fork reprojects exactly"
            }
        ]
