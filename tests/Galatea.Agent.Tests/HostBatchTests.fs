module internal Galatea.Agent.HostBatchTests

open Galatea.Core
open System
open System.Collections.Concurrent
open System.Diagnostics
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Agent
open Galatea.TestSupport
open HostTestSupport

let private batchCase name batches =
    testCaseTask name
    <| fun () ->
        task {
            let calls = List.concat batches

            let signal () =
                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

            let started = calls |> List.map (fun (id, _) -> id, signal ()) |> Map.ofList
            let released = calls |> List.map (fun (id, _) -> id, signal ()) |> Map.ofList

            let tools =
                calls
                |> List.map (fun (id, kind) ->
                    let inlineWait =
                        if List.contains (id, kind) (List.last batches) then
                            within
                        else
                            TimeSpan.FromMilliseconds 10.

                    tool id kind inlineWait (fun _ cancellation ->
                        task {
                            started[id].SetResult()
                            do! released[id].Task.WaitAsync cancellation
                            return Outcome.Returned [ Part.Text id ]
                        }))

            use f =
                fixture (fun config ->
                    { config with
                        toolSnapshot =
                            fun () ->
                                { config.toolSnapshot () with
                                    adapters = tools
                                }
                    })

            let settings =
                { settings PermissionMode.Bypass with
                    tools = calls |> List.map fst |> Set.ofList
                }

            let s = createdIn f settings
            f.model.Reply(fun _ -> turn "work" (calls |> List.map (fun (id, _) -> call id id "{}")))
            f.model.Reply(fun _ -> turn "done" [])
            send f s.id "go"

            for batch, later in List.indexed batches do
                for id, _ in later do
                    do! started[id].Task.WaitAsync within

                match List.tryItem (batch + 1) batches with
                | Some next ->
                    let nextStart = next |> List.map (fun (id, _) -> started[id].Task) |> Task.WhenAny
                    let! first = Task.WhenAny(nextStart :> Task, Task.Delay 100)
                    Expect.isFalse (first = nextStart) "the next batch stays blocked after the inline wait expires"
                | None -> ()

                for id, _ in List.rev later do
                    released[id].SetResult()

                    do!
                        eventually
                            (fun () ->
                                f.store.Tasks s.id
                                |> List.exists (fun task ->
                                    task.callId = id
                                    && task.state = TaskState.Done(Outcome.Returned [ Part.Text id ])))
                            ("completed " + id)

            do! settle f

            let results =
                f.Bodies s.id
                |> List.choose (function
                    | MessageBody.Result(id, reply) -> Some(id, reply)
                    | _ -> None)

            Expect.equal
                results
                (calls
                 |> List.map (fun (id, _) -> id, TaskReply.Finished(Outcome.Returned [ Part.Text id ])))
                "results follow the original call order, including tools that finished in reverse order"
        }

let tests =
    testList
        "batch scheduling/e2e"
        [
            batchCase
                "two reads overlap in one batch"
                [ [ "first", ToolEffect.ReadOnly; "second", ToolEffect.ReadOnly ] ]
            batchCase
                "two edits run in order"
                [
                    [ "first", ToolEffect.IsolatedWrite ]
                    [ "second", ToolEffect.IsolatedWrite ]
                ]
            batchCase
                "an edit finishes before an execute starts"
                [
                    [ "first", ToolEffect.IsolatedWrite ]
                    [ "second", ToolEffect.HostOrExternal ]
                ]
            batchCase
                "read, read, edit, read uses three batches"
                [
                    [ "first", ToolEffect.ReadOnly; "second", ToolEffect.ReadOnly ]
                    [ "third", ToolEffect.IsolatedWrite ]
                    [ "fourth", ToolEffect.ReadOnly ]
                ]

            testCaseTask "a wide read batch admits controls at capacity and refills a single free waiter"
            <| fun () ->
                task {
                    let gate () =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let gates = Array.init 8 (fun _ -> gate ())

                    let prompt =
                        TaskCompletionSource<TaskRecord>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let admitted = ConcurrentQueue<string>()

                    let read =
                        { tool "probe" ToolEffect.ReadOnly Timeout.InfiniteTimeSpan (fun args cancellation ->
                              task {
                                  do! gates[int args].Task.WaitAsync cancellation
                                  return Outcome.Returned [ Part.Text args ]
                              }) with
                            inlineWait =
                                fun args ->
                                    admitted.Enqueue args
                                    ToolInlineWait.Infinite
                        }

                    use f =
                        fixture (fun c ->
                            { c with
                                maxTasks = 2
                                toolSnapshot =
                                    fun () ->
                                        { c.toolSnapshot () with
                                            adapters = [ read ]
                                        }
                                publish =
                                    fun event ->
                                        c.publish event

                                        match event with
                                        | Event.TaskChanged({
                                                                state = (TaskState.Active ActiveTaskState.WaitingForAnswer)
                                                            } as task) -> prompt.TrySetResult(task) |> ignore
                                        | _ -> ()
                            })

                    let s = createdIn f (settings PermissionMode.Bypass)

                    let calls =
                        [
                            for index in 0 .. gates.Length - 1 -> call (string index) "probe" (string index)
                            yield call "question" "ask_user" """{"question":"ready?"}"""
                        ]

                    f.model.Reply(fun _ -> turn "" calls)
                    f.model.Reply(fun _ -> turn "done" [])
                    send f s.id "go"

                    try
                        let! question = prompt.Task.WaitAsync within
                        Expect.sequenceEqual (admitted.ToArray()) [ "0"; "1" ] "the control bypasses a full leaf window"
                        gates[1].SetResult()

                        do! eventually (fun () -> admitted.Count = 3) "one replacement admitted while first is blocked"

                        Expect.sequenceEqual
                            (admitted.ToArray())
                            [ "0"; "1"; "2" ]
                            "the free waiter takes the first deferred call"

                        Expect.isOk (f.host.Respond(question.id, "yes")) "the control is answerable"
                    finally
                        for release in gates do
                            release.TrySetResult() |> ignore

                    do! settle f

                    let paired =
                        f.Bodies s.id
                        |> List.choose (function
                            | MessageBody.Result(id, _) -> Some id
                            | _ -> None)

                    Expect.equal paired (calls |> List.map _.id) "all results commit in original order"
                }

            testCaseTask "queued final reads share one inline window with a real slot occupied"
            <| fun () ->
                task {
                    let admissions = ConcurrentQueue<int64>()
                    let shortWait = TimeSpan.FromMilliseconds 400.
                    let longWait = TimeSpan.FromMilliseconds 800.

                    let read =
                        { tool "queued_read" ToolEffect.ReadOnly longWait (fun args _ -> returned args) with
                            inlineWait =
                                fun args ->
                                    admissions.Enqueue(Stopwatch.GetTimestamp())
                                    toolWait (if args = "0" then shortWait else longWait)
                        }

                    use f =
                        fixture (fun c ->
                            { c with
                                maxTasks = 1
                                toolSnapshot =
                                    fun () ->
                                        let snapshot = c.toolSnapshot ()

                                        { snapshot with
                                            adapters = read :: snapshot.adapters
                                        }
                            })

                    let holder = createdIn f (settings PermissionMode.Bypass)

                    let reader =
                        createdIn
                            f
                            { settings PermissionMode.Bypass with
                                tools = Set.singleton read.spec.name
                            }

                    f.model.Reply(fun _ -> turn "" [ call "hold" "slow" "{}" ])
                    f.model.Reply(fun _ -> turn "holding" [])
                    send f holder.id "start"
                    let! idle = whenStepsIdle f.host f.store within
                    Expect.isTrue idle "the holder returned its background handle"

                    do!
                        eventually
                            (fun () ->
                                let _, running, _, _ = f.host.RuntimeMetrics()
                                running = 1)
                            "the background task owns the execution slot"

                    let calls = [ for i in 0..30 -> call (string i) read.spec.name (string i) ]
                    f.model.Reply(fun _ -> turn "" calls)
                    f.model.Reply(fun _ -> turn "queued" [])
                    let start = Stopwatch.GetTimestamp()
                    send f reader.id "read"
                    let! idle = whenStepsIdle f.host f.store within
                    Expect.isTrue idle "the batch returned while the holder kept its slot"

                    let times = admissions.ToArray()
                    Expect.hasLength times calls.Length "every proposal was considered"
                    let tolerance = TimeSpan.FromMilliseconds 10.

                    Expect.isGreaterThanOrEqual
                        (Stopwatch.GetElapsedTime(start, times[1]))
                        (shortWait - tolerance)
                        "the second admission waits for the first inline reply"

                    Expect.isGreaterThanOrEqual
                        (Stopwatch.GetElapsedTime(start, times[2]))
                        (longWait - tolerance)
                        "the second read keeps its own longer deadline"

                    let queued = f.store.Tasks reader.id |> Seq.map (fun t -> t.callId, t) |> Map.ofSeq

                    let results =
                        f.Bodies reader.id
                        |> List.choose (function
                            | MessageBody.Result(id, reply) -> Some(id, reply)
                            | _ -> None)

                    let expected =
                        calls
                        |> List.mapi (fun i c ->
                            let record = queued[c.id]

                            match record.state with
                            | TaskState.Active ActiveTaskState.Pending when i < 3 ->
                                c.id, TaskReply.Started(record.id, record.output)
                            | TaskState.Done(Outcome.Denied reason as refusal) when i >= 3 ->
                                Expect.stringContains reason "capacity" "overload refusal"
                                c.id, TaskReply.Finished refusal
                            | state -> failtestf "unexpected admission for call %d: %O" i state)

                    Expect.equal results expected "handles and refusals follow submission order"

                    // The fourth admission follows the last inline wait. Exclude persistence of 28 refusals.
                    Expect.isLessThan
                        (Stopwatch.GetElapsedTime(times[0], times[3]))
                        (longWait + TimeSpan.FromMilliseconds 400.)
                        "all three inline waits share one deadline window"
                }

            testCaseTask "a queued edit cannot start after stop or revocation"
            <| fun () ->
                task {
                    for revoke in [ false; true ] do
                        let mutable called = false

                        let patch =
                            tool "apply_patch" ToolEffect.IsolatedWrite TimeSpan.Zero (fun _ _ ->
                                called <- true
                                returned "unexpected")

                        let mutable revoked = false
                        let deny = Rule.parse patch.spec.name |> Result.defaultWith failtest

                        use f =
                            fixture (fun c ->
                                { c with
                                    maxTasks = 1
                                    editRevision = fun _ -> Ok EditRevision.Missing
                                    rules =
                                        fun () ->
                                            let rules = c.rules ()
                                            if revoked then { rules with deny = [ deny ] } else rules
                                    toolSnapshot =
                                        fun () ->
                                            let snapshot = c.toolSnapshot ()

                                            { snapshot with
                                                adapters = patch :: snapshot.adapters
                                            }
                                })

                        let holder = createdIn f askSettings

                        let editor =
                            createdIn
                                f
                                { askSettings with
                                    tools = Set.ofList [ patch.spec.name; "probe" ]
                                }

                        f.model.Reply(fun _ -> turn "" [ call "hold" "slow" "{}" ])
                        f.model.Reply(fun _ -> turn "holding" [])
                        send f holder.id "hold"
                        let! idle = whenStepsIdle f.host f.store within
                        Expect.isTrue idle "the holder detached"

                        f.model.Reply(fun _ -> turn "" [ call "edit" patch.spec.name "{}"; call "test" "probe" "{}" ])
                        f.model.Reply(fun _ -> turn "done" [])
                        f.model.Reply(fun _ -> turn "done" [])
                        send f editor.id "change"

                        do!
                            eventually
                                (fun () ->
                                    let _, running, queued, _ = f.host.RuntimeMetrics()
                                    running = 1 && queued = 1)
                                "patch awaits a grant"

                        let row = f.store.Tasks editor.id |> List.exactlyOne

                        if revoke then
                            revoked <- true
                        else
                            f.host.Interrupt editor.id

                            do!
                                eventually
                                    (fun () -> (f.store.Task row.id).Value.state = TaskState.Done Outcome.Cancelled)
                                    "stop settles before capacity returns"

                        f.release.SetResult()
                        do! settle f
                        let record = f.store.Tasks editor.id |> List.exactlyOne

                        match revoke, record.state with
                        | true, TaskState.Done(Outcome.Denied reason) ->
                            Expect.stringContains reason "authority" "rules rechecked"
                        | false, TaskState.Done Outcome.Cancelled -> ()
                        | _, state -> failtestf "unexpected edit state %O" state

                        Expect.isNone record.startedAt "no grant"
                        Expect.isFalse called "adapter never entered"
                        Expect.isEmpty (f.store.PendingEdits()) "no outstanding edit"

                        Expect.isTrue
                            (hasResult
                                "test"
                                (function
                                | TaskReply.Finished _ -> true
                                | _ -> false)
                                (f.Bodies editor.id))
                            "later call paired without running"
                }

            testCaseTask "interrupt skips later batches and pairs every call"
            <| fun () ->
                task {
                    let entered =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let release =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let edit =
                        tool "edit" ToolEffect.IsolatedWrite within (fun _ cancellation ->
                            task {
                                entered.SetResult()
                                do! release.Task.WaitAsync cancellation
                                return Outcome.Returned [ Part.Text "done" ]
                            })

                    use f =
                        fixture (fun config ->
                            { config with
                                toolSnapshot =
                                    fun () ->
                                        { config.toolSnapshot () with
                                            adapters = edit :: (config.toolSnapshot ()).adapters
                                        }
                            })

                    let s =
                        createdIn
                            f
                            { settings PermissionMode.Bypass with
                                tools = Set.ofList [ "edit"; "run" ]
                            }

                    f.model.Reply(fun _ -> turn "work" [ call "first" "edit" "{}"; call "second" "run" "ok" ])
                    send f s.id "go"
                    do! entered.Task.WaitAsync within
                    f.host.Interrupt s.id
                    let! idle = whenStepsIdle f.host f.store within
                    Expect.isTrue idle "interrupt ends the batch wait"

                    let tasks = f.store.Tasks s.id
                    Expect.hasLength tasks 1 "only the first call was admitted"
                    let running = tasks.Head

                    Expect.equal
                        running.state
                        (TaskState.Active ActiveTaskState.Running)
                        "the started task continues in the background"

                    let tail = f.Bodies s.id |> List.skip 2

                    Expect.equal
                        tail
                        [
                            MessageBody.Result("first", TaskReply.Started(running.id, running.output))
                            MessageBody.Result("second", TaskReply.Finished Outcome.Cancelled)
                            MessageBody.Notice "Interrupted."
                        ]
                        "the turn has one ordered result per call before the interruption notice"

                    f.model.Reply(fun _ -> turn "done" [])
                    release.SetResult()
                    do! settle f

                    Expect.equal
                        (notifications (f.Bodies s.id) |> List.map fst)
                        [ running.id ]
                        "the interrupted task reports its completion"
                }
        ]
