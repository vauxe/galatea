module Galatea.Agent.TransitionTests

open System
open Expecto
open FsCheck
open FsCheck.FSharp
open Galatea.Agent

let private config =
    Config.QuickThrowOnFailure.WithMaxTest(400).WithEndSize(40).WithQuietOnSuccess(true)

/// Events that can reach one task in any order.
type private TaskEvent =
    | Finish
    | WaitEnds

[<RequireQualifiedAccess>]
type private LoopOperation =
    | Wake
    | Finish
    | Interrupt

let private outcome = Outcome.Returned [ Part.Text "done" ]

let private reports (background: bool) (events: TaskEvent list) =
    let id = TaskId "t"

    events
    |> List.fold
        (fun (state, reports) event ->
            match event with
            | Finish ->
                let next, report = HostState.taskFinished id outcome state
                next, report :: reports
            | WaitEnds ->
                let next, report = HostState.waitEnded id state
                next, report :: reports)
        (HostState.taskStarted id background HostState.empty, [])
    |> fun (state, reports) -> state, List.rev reports

/// Every task delivers its result exactly once: inline to the waiting step, or as one notification.
let private deliveredOnce (reports: Report list) =
    let inlineCount =
        reports
        |> List.filter (function
            | Report.Inline _ -> true
            | _ -> false)
        |> List.length

    let notifyCount =
        reports
        |> List.filter (function
            | Report.Notify _ -> true
            | _ -> false)
        |> List.length

    let handed =
        reports
        |> List.exists (function
            | Report.Background -> true
            | _ -> false)

    (inlineCount = 1 && notifyCount = 0 && not handed)
    || (inlineCount = 0 && notifyCount = 1 && handed)

let private session = SessionId "s"

let private message id parent body : Message =
    {
        id = MessageId id
        session = session
        parent = parent |> Option.map MessageId
        at = DateTimeOffset.UnixEpoch
        body = body
    }

let private task turn id callId state : TaskRecord =
    {
        id = TaskId id
        session = session
        turn = turn
        callId = callId
        name = "run"
        arguments = ""
        state = state
        facts = None
        output = FileRef("tasks/" + id)
        startedAt = None
        finishedAt = None
    }

let private stateGen =
    Gen.elements
        [
            TaskState.Pending
            TaskState.WaitingForPermission(Some "/work")
            TaskState.WaitingForAnswer
            TaskState.Running
            TaskState.Done(Outcome.Returned [])
        ]

let tests =
    testList
        "transitions"
        [
            testList
                "properties/unit"
                [
                    testCase "only read, agent, and harness tools can share a batch"
                    <| fun () ->
                        let calls =
                            [
                                ToolKind.Read
                                ToolKind.Agent
                                ToolKind.Harness
                                ToolKind.Edit
                                ToolKind.External
                                ToolKind.Shell
                                ToolKind.External
                                ToolKind.Read
                            ]

                        Expect.equal
                            (Loop.toolBatches Loop.isConcurrencySafe calls)
                            [
                                [ ToolKind.Read; ToolKind.Agent; ToolKind.Harness ], true
                                [ ToolKind.Edit ], false
                                [ ToolKind.External ], false
                                [ ToolKind.Shell ], false
                                [ ToolKind.External ], false
                                [ ToolKind.Read ], true
                            ]
                            "safe runs and serial singletons follow the order of the turn"

                    testCase "tool batches preserve order and form maximal runs of safe calls"
                    <| fun () ->
                        Check.One(
                            config,
                            fun (flags: bool list) ->
                                let original = List.indexed flags
                                let batches = Loop.toolBatches snd original

                                List.collect fst batches = original
                                && (batches
                                    |> List.forall (function
                                        | [ (_, false) ], false -> true
                                        | (_ :: _ as run), true -> List.forall snd run
                                        | _ -> false))
                                && (batches |> List.pairwise |> List.forall (fun ((_, a), (_, b)) -> not (a && b)))
                        )

                    testCase "a task finishing in any order relative to its wait reports exactly once"
                    <| fun () ->
                        let events =
                            Gen.elements [ [ Finish; WaitEnds ]; [ WaitEnds; Finish ] ] |> Arb.fromGen

                        Check.One(
                            config,
                            Prop.forAll events (fun order ->
                                let state, reported = reports false order
                                deliveredOnce reported && state.tasks.IsEmpty)
                        )

                    testCase "a task started in the background always notifies once"
                    <| fun () ->
                        let state, reported = reports true [ Finish ]
                        Expect.equal reported [ Report.Notify outcome ] "notified"
                        Expect.isTrue state.tasks.IsEmpty "slot released"

                    testCase "a Session never runs two loops and a wake during a loop reruns once"
                    <| fun () ->
                        let operations =
                            Gen.listOf (
                                Gen.elements [ LoopOperation.Wake; LoopOperation.Finish; LoopOperation.Interrupt ]
                            )
                            |> Arb.fromGen

                        Check.One(
                            config,
                            Prop.forAll operations (fun ops ->
                                let id = SessionId "s"

                                ((HostState.empty, false, false), ops)
                                ||> List.fold (fun (state, expectedRunning, expectedPending) op ->
                                    let next, running, pending =
                                        match op with
                                        | LoopOperation.Wake ->
                                            let next, start = HostState.wake id state
                                            Expect.equal start (not expectedRunning) "a wake starts only an idle loop"
                                            next, true, expectedRunning || expectedPending
                                        | LoopOperation.Finish ->
                                            let next, again = HostState.loopEnded id state
                                            let rerun = expectedRunning && expectedPending

                                            Expect.equal
                                                again
                                                rerun
                                                "a finished loop reruns only after a pending wake"

                                            if not expectedRunning then
                                                Expect.equal
                                                    next
                                                    state
                                                    "finishing an idle loop leaves state unchanged"

                                            if rerun then
                                                let next, start = HostState.wake id next
                                                Expect.isTrue start "the host can start the rerun"
                                                next, true, false
                                            else
                                                next, false, false
                                        | LoopOperation.Interrupt ->
                                            HostState.interrupt id state, expectedRunning, false

                                    Expect.equal
                                        (next.stepping.Contains id)
                                        running
                                        "the stepping set tracks running loops"

                                    Expect.equal (next.rerun.Contains id) pending "the rerun set tracks pending wakes"
                                    next, running, pending)
                                |> ignore)
                        )

                    testCase "recovery settles every unfinished task and answers each unpaired call once"
                    <| fun () ->
                        let cases =
                            gen {
                                let! states = Gen.listOfLength 4 stateGen
                                let! answered = Gen.listOfLength 4 (Gen.elements [ true; false ])
                                let! notified = Gen.listOfLength 4 (Gen.elements [ true; false ])
                                return List.zip3 states answered notified
                            }
                            |> Arb.fromGen

                        Check.One(
                            config,
                            Prop.forAll cases (fun specs ->
                                let calls =
                                    specs
                                    |> List.mapi (fun i _ ->
                                        {
                                            id = $"c%d{i}"
                                            name = "run"
                                            arguments = ""
                                        })

                                let assistant =
                                    message
                                        "a"
                                        None
                                        (MessageBody.Assistant
                                            {
                                                model = "m"
                                                parts = []
                                                calls = calls
                                                reasoning = None
                                                native = None
                                                usage = Usage.zero
                                                stop = StopReason.ToolUse
                                            })

                                let tasks =
                                    specs
                                    |> List.mapi (fun i (state, _, _) -> task assistant.id $"t%d{i}" $"c%d{i}" state)

                                let results =
                                    specs
                                    |> List.mapi (fun i (_, answered, _) -> i, answered)
                                    |> List.filter snd
                                    |> List.map (fun (i, _) ->
                                        message
                                            $"r%d{i}"
                                            (Some "a")
                                            (MessageBody.Result(
                                                $"c%d{i}",
                                                TaskReply.Started(TaskId $"t%d{i}", FileRef "x")
                                            )))

                                let reports =
                                    specs
                                    |> List.mapi (fun i (_, answered, notified) -> i, (answered && notified))
                                    |> List.filter snd
                                    |> List.map (fun (i, _) ->
                                        message
                                            $"n%d{i}"
                                            (Some "a")
                                            (MessageBody.Input(Source.Task(TaskId $"t%d{i}"), [])))

                                let plan = Recovery.plan tasks (assistant :: (results @ reports))

                                let unfinished =
                                    tasks
                                    |> List.filter (fun t ->
                                        match t.state with
                                        | TaskState.Done _ -> false
                                        | _ -> true)
                                    |> List.map _.id
                                    |> Set.ofList

                                let answeredCalls =
                                    specs
                                    |> List.mapi (fun i (_, answered, _) -> $"c%d{i}", answered)
                                    |> List.filter snd
                                    |> List.map fst
                                    |> Set.ofList

                                let notices =
                                    specs
                                    |> List.mapi (fun i (_, answered, notified) ->
                                        TaskId $"t%d{i}", answered && not notified)
                                    |> List.filter snd
                                    |> List.map fst

                                let realResults =
                                    List.zip tasks specs
                                    |> List.choose (fun (task, (state, answered, _)) ->
                                        match state with
                                        | TaskState.Done outcome when not answered ->
                                            Some(task.callId, TaskReply.Finished outcome)
                                        | _ -> None)

                                Set.ofList (List.map fst plan.settle) = unfinished
                                && Set.ofList (List.map fst plan.results) =
                                    (Set.ofList (calls |> List.map (fun (call: ToolCall) -> call.id)) - answeredCalls)
                                && List.length plan.results = Set.count (Set.ofList (List.map fst plan.results))
                                && List.map fst plan.notices = notices
                                && List.forall (fun pair -> List.contains pair plan.results) realResults)
                        )

                    testCase "large text results are saved with a preview and small ones stay inline"
                    <| fun () ->
                        let outcome, files =
                            Loop.saveLarge
                                10
                                (TaskId "t")
                                (Outcome.Returned [ Part.Text "short"; Part.Text(String('x', 25)) ])

                        match outcome with
                        | Outcome.Returned [ Part.Text "short"; Part.Saved(FileRef path, preview) ] ->
                            Expect.equal preview (String('x', 10)) "the preview also respects the inline limit"
                            Expect.equal files [ path, String('x', 25) ] "saved file"
                        | other -> failtestf "unexpected %A" other

                    testCase "saved previews cut before a surrogate pair at both preview limits"
                    <| fun () ->
                        for prefix, inlineChars in [ 1, 2; 1_999, 3_000 ] do
                            let start = String('x', prefix)
                            let full = start + "🙂" + String('y', 3_000)

                            let reply, files =
                                Loop.saveLarge inlineChars (TaskId "t") (Outcome.Returned [ Part.Text full ])

                            match reply with
                            | Outcome.Returned [ Part.Saved(FileRef path, preview) ] ->
                                Expect.equal preview start "the truncated preview is valid UTF-16"
                                Expect.equal files [ path, full ] "the full bytes are retained"
                            | other -> failtestf "Expected a saved result, got %A" other

                    testCase "UTF-16 prefixes respect surrogate pairs and discard trailing high surrogates"
                    <| fun () ->
                        Expect.equal (TextBoundary.prefix 2 "x🌊y") "x" "split pair"
                        Expect.equal (TextBoundary.prefix 3 "x🌊y") "x🌊" "complete pair"
                        Expect.equal (TextBoundary.prefix 4 ("x" + string (char 0xD800))) "x" "isolated high surrogate"
                        Expect.equal (TextBoundary.prefix 0 "🌊") "" "empty prefix"

                    testCase "only rate limits and outages that did not start are retried"
                    <| fun () ->
                        let error kind started =
                            {
                                kind = kind
                                message = ""
                                started = started
                                retryAfter = None
                            }

                        let delay = TimeSpan.FromSeconds 1.

                        Expect.equal
                            (Loop.retryWait (error ProviderErrorKind.RateLimit false) delay)
                            (Some delay)
                            "rate limit"

                        Expect.isNone (Loop.retryWait (error ProviderErrorKind.RateLimit true) delay) "started"
                        Expect.isNone (Loop.retryWait (error ProviderErrorKind.Authentication false) delay) "auth"

                        Expect.equal
                            (Loop.retryWait
                                { error ProviderErrorKind.Unavailable false with
                                    retryAfter = Some(TimeSpan.FromMinutes 5.)
                                }
                                delay)
                            None
                            "server cooldown exceeds the automatic retry budget"

                    testCase "retry jitter preserves immediate retries and server-directed waits"
                    <| fun () ->
                        let delay = TimeSpan.FromSeconds 10.

                        let retry =
                            {
                                kind = ProviderErrorKind.RateLimit
                                message = ""
                                started = false
                                retryAfter = None
                            }

                        Expect.equal
                            (Loop.jitteredRetryWait 0. retry delay)
                            (Some(TimeSpan.FromSeconds 7.5))
                            "low sample"

                        Expect.equal (Loop.jitteredRetryWait 0.5 retry delay) (Some delay) "midpoint"

                        Expect.equal
                            (Loop.jitteredRetryWait 0.99 retry (TimeSpan.FromSeconds 60.))
                            (Some(TimeSpan.FromSeconds 60.))
                            "cap"

                        Expect.equal (Loop.jitteredRetryWait 0. retry TimeSpan.Zero) (Some TimeSpan.Zero) "immediate"
                        let after = TimeSpan.FromSeconds 11.

                        Expect.equal
                            (Loop.jitteredRetryWait 0. { retry with retryAfter = Some after } delay)
                            (Some after)
                            "Retry-After floor"

                        for delay, after, expected in [ 0., 30., 30.; 10., 9., 9.; 10., 60., 60. ] do
                            let error =
                                { retry with
                                    retryAfter = Some(TimeSpan.FromSeconds after)
                                }

                            Expect.equal
                                (Loop.jitteredRetryWait 0. error (TimeSpan.FromSeconds delay))
                                (Some(TimeSpan.FromSeconds expected))
                                "Retry-After is a strict lower bound"
                ]
        ]
