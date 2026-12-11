module internal Galatea.Agent.HostUnitTests

open System
open System.IO
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Expecto
open Galatea.Agent
open Galatea.TestSupport
open HostTestSupport

let tests =
    testList
        "unit"
        [
            testCaseTask "a cancellation callback failure preserves the worker exception"
            <| fun () ->
                task {
                    let operation = OperationCancellation(new CancellationTokenSource())
                    let original = IOException "Worker failed."
                    let callback = InvalidOperationException "Cancellation callback failed."
                    use _callback = operation.Token.Register(fun () -> raise callback)
                    let cancelled = operation.Cancel()
                    let worker = operation.Run(fun () -> Task.FromException<unit> original)

                    try
                        do! worker.WaitAsync within
                        failtest "The worker should have failed."
                    with :? IOException as observed ->
                        Expect.isTrue
                            (obj.ReferenceEquals(observed, original))
                            "the worker's original exception escapes"

                        let cleanup = nonNull observed.Data["Cancellation cleanup"] :?> AggregateException
                        Expect.equal cleanup.InnerException callback "the callback failure remains available"
                        Expect.isTrue cancelled.IsFaulted "the cancellation has finished"
                }

            testCaseTask "a side-question cancellation is returned even if a cancellation callback throws"
            <| fun () ->
                task {
                    let entered = signal ()

                    use f =
                        fixture (fun config ->
                            { config with
                                model =
                                    fun _ ->
                                        {
                                            stream =
                                                fun _ _ token ->
                                                    task {
                                                        token.Register(fun () ->
                                                            raise (
                                                                InvalidOperationException
                                                                    "Cancellation callback failed."
                                                            ))
                                                        |> ignore

                                                        entered.SetResult()
                                                        do! Task.Delay(Timeout.InfiniteTimeSpan, token)
                                                        return failtest "The side question should have been cancelled."
                                                    }
                                        }
                            })

                    let session = createdIn f (settings PermissionMode.Ask)
                    let question = f.host.SideQuestion(session.id, "question", CancellationToken.None)
                    do! entered.Task.WaitAsync within
                    f.host.Interrupt session.id
                    let! result = question.WaitAsync within

                    Expect.equal
                        result
                        (Error "The side question was cancelled or timed out.")
                        "the cancellation is returned"
                }

            testCaseTask "settlement I/O failure reaches waiters and host diagnostics after release"
            <| fun () ->
                task {
                    use f = fixture id
                    let session = createdIn f (settings PermissionMode.Ask)
                    let call = call "c" "probe" "{}"
                    let time = DateTimeOffset.UtcNow

                    let origin =
                        f.store.Append(session.id, MessageBody.Assistant(turn "" [ call ]), time)

                    let row =
                        f.store.CreateTask(
                            session.id,
                            call,
                            (TaskState.Active ActiveTaskState.Running),
                            origin.message.id
                        )

                    let diagnosed =
                        TaskCompletionSource<SessionId * string>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let runtime =
                        SessionCoordinator (function
                            | Event.SessionFault(id, error) -> diagnosed.SetResult(id, error)
                            | _ -> ())

                    use _runtime =
                        { new IDisposable with
                            member _.Dispose() = runtime.Complete()
                        }

                    use runner =
                        new HostTaskRunner(f.store, f.config, CancellationToken.None, runtime.Owner)

                    let failure = IOException "injected settlement failure"
                    let mutable reported = false

                    let completion, worker =
                        runner.Start(
                            row,
                            CancellationToken.None,
                            (fun _ -> true),
                            (fun _ _ -> Task.FromResult(ToolResult.ofOutcome (Outcome.Returned []))),
                            (fun _ -> raise failure),
                            (fun outcome release ->
                                release ()
                                Expect.isNone outcome "uncommitted outcome withheld"
                                None),
                            (fun _ -> reported <- true)
                        )

                    runtime.Track(session.id, worker)
                    let! owner, error = diagnosed.Task.WaitAsync within

                    let! drained =
                        SessionCoordinator.WaitForIdle(Some within, fun () -> runtime.PendingWorkSnapshot())

                    Expect.isTrue drained "fault reporting and tracking completed"
                    Expect.equal owner session.id "correct Session"
                    Expect.equal error failure.Message "original failure is visible"

                    Expect.isTrue
                        (obj.ReferenceEquals((nonNull completion.Exception).GetBaseException(), failure))
                        "original exception"

                    Expect.throwsT<IOException> (fun () -> completion.GetAwaiter().GetResult()) "faulted completion"

                    Expect.equal runner.Counts (0, 0) "leaf slot released"
                    Expect.isFalse (runner.IsActive row.id) "token removed"
                    Expect.isFalse reported "no success notification"

                    Expect.equal
                        (f.store.Task row.id).Value.state
                        (TaskState.Active ActiveTaskState.Running)
                        "durable state available for recovery"
                }

            testCaseTask "a saturated tool queue cancels and drains without starting pending tools"
            <| fun () ->
                task {
                    use f = fixture id
                    use shutdown = new CancellationTokenSource()
                    let owner = ScheduleOwner()

                    use runner =
                        new HostTaskRunner(f.store, { f.config with maxTasks = 1 }, shutdown.Token, owner)

                    let session = createdIn f (settings PermissionMode.Ask)
                    let time = DateTimeOffset.UtcNow

                    let entered =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let release =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let start name run =
                        let call = call name "probe" "{}"

                        let origin =
                            f.store.Append(session.id, MessageBody.Assistant(turn "" [ call ]), time)

                        let record =
                            f.store.CreateTask(
                                session.id,
                                call,
                                TaskState.Active ActiveTaskState.Pending,
                                origin.message.id
                            )

                        let _, worker =
                            runner.Start(
                                record,
                                CancellationToken.None,
                                (fun _ -> true),
                                run,
                                (fun result ->
                                    f.store.SetTaskState(record.id, TaskState.Done result.outcome, time) |> ignore
                                    true),
                                (fun _ release ->
                                    release ()
                                    None),
                                ignore
                            )

                        record.id, worker

                    let _, running =
                        start "running" (fun _ token ->
                            task {
                                entered.SetResult()
                                do! release.Task.WaitAsync token
                                return ToolResult.ofOutcome (Outcome.Returned [])
                            })

                    do! entered.Task.WaitAsync within
                    let mutable starts = 0

                    let queued _ _ =
                        Interlocked.Increment(&starts) |> ignore
                        Task.FromResult(ToolResult.ofOutcome (Outcome.Returned []))

                    let stopped, stoppedWorker = start "stop" queued
                    let pending, pendingWorker = start "pending" queued

                    try
                        Expect.equal runner.Counts (1, 2) "only the slot holder starts"
                        do! runner.Cancel(stopped).WaitAsync within
                        do! stoppedWorker.WaitAsync within
                        Expect.equal runner.Counts (1, 1) "stopping removes the queued entry"

                        do! shutdown.CancelAsync()
                        do! Task.WhenAll(running, pendingWorker).WaitAsync within

                        Expect.equal starts 0 "neither queued tool starts"
                        Expect.equal runner.Counts (0, 0) "shutdown drains the queue"

                        for id in [ stopped; pending ] do
                            Expect.equal
                                (f.store.Task id).Value.state
                                (TaskState.Done Outcome.Cancelled)
                                "unstarted tool outcome"
                    finally
                        release.TrySetResult() |> ignore
                }

            for cancel, maxTasks in [ true, 1; false, 0; false, -1 ] do
                let name =
                    if cancel then
                        "external Host cancellation settles queued leaves before shutdown"
                    else
                        $"Host capacity %d{maxTasks} admits one leaf and drains the queue in FIFO order"

                testCaseTask name
                <| fun () ->
                    task {
                        let root = Directory.CreateTempSubdirectory("galatea-leaves-")

                        try
                            use store = Store.Open root.FullName
                            use cancellation = new CancellationTokenSource()
                            let model = FakeModel()
                            let entered = Array.init 3 (fun _ -> signal ())
                            let release = Array.init 3 (fun _ -> signal ())

                            let adapter =
                                { tool "probe" ToolKind.Read TimeSpan.Zero (fun arguments _ ->
                                      task {
                                          let index = int arguments
                                          entered[index].SetResult()
                                          do! release[index].Task.WaitAsync within
                                          return Outcome.Returned []
                                      }) with
                                    inlineWait = fun _ -> ToolInlineWait.Background
                                }

                            let config =
                                { HostConfig.defaults store (fun _ -> model.Adapter) [ adapter ] with
                                    maxTasks = maxTasks
                                }

                            use host = Host.Start(store, config, cancellation = cancellation.Token)

                            let session =
                                host.CreateSession(store, settings PermissionMode.Bypass)
                                |> Result.defaultWith failtest

                            model.Reply(fun _ ->
                                turn "" [ for index in 0..2 -> call (string index) "probe" (string index) ])

                            for _ in 0..3 do
                                model.Reply(fun _ -> turn "done" [])

                            host.Send(session.id, [ Part.Text "start" ])
                            |> Result.defaultWith failtest
                            |> ignore

                            try
                                do! entered[0].Task.WaitAsync within
                                let! stepsIdle = whenStepsIdle host store within
                                Expect.isTrue stepsIdle "the model has received handles for the batch"
                                let _, running, pending, limit = host.RuntimeMetrics()
                                Expect.equal (running, pending, limit) (1, 2, 1) "one shared effective capacity"

                                if cancel then
                                    do! cancellation.CancelAsync().WaitAsync within

                                    do!
                                        eventually
                                            (fun () ->
                                                store.Tasks session.id
                                                |> List.filter (fun row -> row.callId <> "0")
                                                |> List.forall (fun row ->
                                                    row.state = TaskState.Done Outcome.Cancelled))
                                            "both queued leaves settle while the first still owns the slot"

                                    Expect.isFalse entered[1].Task.IsCompleted "the second leaf never starts"
                                    Expect.isFalse entered[2].Task.IsCompleted "the third leaf never starts"
                                    release[0].SetResult()
                                else
                                    release[0].SetResult()
                                    do! entered[1].Task.WaitAsync within
                                    Expect.isFalse entered[2].Task.IsCompleted "the third leaf waits behind the second"
                                    release[1].SetResult()
                                    do! entered[2].Task.WaitAsync within
                                    release[2].SetResult()

                                let! idle = host.WhenIdle within
                                Expect.isTrue idle "all leaves settle before ShutdownAsync"
                            finally
                                for gate in release do
                                    gate.TrySetResult() |> ignore
                        finally
                            root.Delete true
                    }

            testCaseTask "deletion stays committed when SQLite refuses to clear its cleanup intent"
            <| fun () ->
                task {
                    use f = fixture id
                    let session = createdIn f (settings PermissionMode.Ask)
                    let path = f.store.SessionDirectory session.id
                    Directory.CreateDirectory path |> ignore

                    let execute sql =
                        f.store.WriteTransaction(fun tx ->
                            StoreSql.execute tx sql [] |> ignore
                            Ok())
                        |> Result.defaultWith failtest

                    execute
                        "CREATE TRIGGER refuse_cleanup BEFORE DELETE ON session_cleanup BEGIN SELECT RAISE(ABORT,'cleanup write refused'); END"

                    let! deleted = f.host.Delete(session.id, true)
                    Expect.isOk deleted "committed deletion is reported as successful"
                    Expect.isNone (f.store.Session session.id) "the Session row is gone"
                    Expect.isFalse (Directory.Exists path) "the directory was removed"

                    Expect.equal
                        (BackupFiles.deletedSessionDirectories f.store.Directory)
                        (Set.singleton (sessionText session.id))
                        "the cleanup intent remains"

                    execute "DROP TRIGGER refuse_cleanup"
                    f.store.ReclaimDeletedDirectories()

                    Expect.isEmpty
                        (BackupFiles.deletedSessionDirectories f.store.Directory)
                        "retry clears the cleanup intent"
                }

            testCaseTask "suspended settlement faults drain the turn and wait for throwing fault subscribers"
            <| fun () ->
                task {
                    let entered =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let finish =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let announced =
                        TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)

                    use releaseSubscriber = new ManualResetEventSlim()
                    let mutable executions = 0

                    let adapter =
                        tool "run" ToolKind.External Timeout.InfiniteTimeSpan (fun _ cancellation ->
                            task {
                                Interlocked.Increment(&executions) |> ignore
                                entered.SetResult()
                                do! finish.Task.WaitAsync cancellation
                                return Outcome.Returned []
                            })

                    use f =
                        fixture (fun config ->
                            { config with
                                toolSnapshot = fun () -> ToolSnapshot.defaults [ adapter ]
                                publish =
                                    fun event ->
                                        config.publish event

                                        match event with
                                        | Event.SessionFault(_, message) ->
                                            announced.SetResult message

                                            if not (releaseSubscriber.Wait within) then
                                                failtest "subscriber was never released"

                                            invalidOp "injected subscriber fault"
                                        | _ -> ()
                            })

                    let session = createdIn f (settings PermissionMode.Ask)
                    f.model.Reply(fun _ -> turn "" [ call "c" "run" "{}" ])
                    let receipt = sendWhenIdle f session.id "approve tool"
                    do! settle f
                    let record = f.store.Tasks session.id |> List.exactlyOne
                    f.host.Answer(record.id, true) |> Result.defaultWith failtest
                    do! entered.Task.WaitAsync within
                    do! eventually (fun () -> not (f.host.IsStepping session.id)) "approved worker is parked"

                    let execute sql =
                        f.store.WriteTransaction(fun tx ->
                            StoreSql.execute tx sql [] |> ignore
                            Ok())
                        |> Result.defaultWith failtest

                    execute
                        "CREATE TRIGGER refuse_settle BEFORE UPDATE OF done ON tasks WHEN NEW.done=1 BEGIN SELECT RAISE(ABORT,'suspended settle fault'); END"

                    let steps = whenStepsIdle f.host f.store within
                    finish.SetResult()

                    try
                        let! message = announced.Task.WaitAsync within
                        Expect.stringContains message "suspended settle fault" "fault reached the subscriber"
                        let! idle = steps
                        Expect.isTrue idle "suspended turn released its waiters"
                        let! idle = f.host.WhenIdle TimeSpan.Zero
                        Expect.isFalse idle "fault publication still owns work"
                    finally
                        releaseSubscriber.Set()

                    do! settle f

                    Expect.equal
                        (f.store.Task record.id).Value.state
                        (TaskState.Active ActiveTaskState.Running)
                        "no fabricated outcome"

                    Expect.hasLength f.model.Requests 1 "failed settlement stops the turn"

                    Expect.contains
                        f.events
                        (Event.TurnFinished(session.id, receipt.message.id))
                        "client receipt released"

                    (f.host :> IDisposable).Dispose()
                    execute "DROP TRIGGER refuse_settle"
                    use _restarted = HostTestSupport.recoverHost (f.store, f.config)
                    let unknown = Outcome.Unknown Recovery.interrupted

                    Expect.equal
                        (f.store.Task record.id).Value.state
                        (TaskState.Done unknown)
                        "restart reconciles the row"

                    Expect.contains
                        (f.Bodies session.id)
                        (MessageBody.Result("c", TaskReply.Finished unknown))
                        "restart pairs the tool call"

                    Expect.equal executions 1 "the approved effect was never replayed"
                }

            testCaseTask "host publishes settlement persistence failures without reporting a cancelled tool"
            <| fun () ->
                task {
                    use f = fixture id
                    let session = createdIn f (settings PermissionMode.Bypass)

                    f.store.WriteTransaction(fun tx ->
                        StoreSql.execute
                            tx
                            "CREATE TRIGGER refuse_settle BEFORE UPDATE OF done ON tasks WHEN NEW.done=1 BEGIN SELECT RAISE(ABORT,'injected settle fault'); END"
                            []
                        |> ignore

                        Ok())
                    |> Result.defaultWith failtest

                    f.model.Reply(fun _ -> turn "" [ call "c" "probe" "{}" ])
                    send f session.id "run tool"

                    do!
                        eventually
                            (fun () ->
                                f.events
                                |> Seq.exists (function
                                    | Event.SessionFault(id, reason) when id = session.id ->
                                        reason.Contains("injected settle fault")
                                    | _ -> false))
                            "live fault publication"

                    do! eventually (fun () -> not (f.host.IsStepping session.id)) "step released"
                    let record = f.store.Tasks session.id |> List.exactlyOne

                    Expect.equal
                        record.state
                        (TaskState.Active ActiveTaskState.Running)
                        "startup recovery owns the unfinished task"

                    Expect.contains
                        (f.Bodies session.id)
                        (MessageBody.Result("c", TaskReply.Started(record.id, record.output)))
                        "durable handle is preserved"

                    Expect.equal f.model.Requests.Length 1 "failed inline settlement stops the current turn"
                }

            testCaseTask "server cooldown above the budget stops after one request and surfaces the wait"
            <| fun () ->
                task {
                    use f = fixture id
                    let session = createdIn f (settings PermissionMode.Ask)

                    f.model.Fail
                        {
                            kind = ProviderErrorKind.RateLimit
                            started = false
                            message = "busy"
                            retryOverride = None
                            retryAfter = Some(TimeSpan.FromSeconds 61.)
                        }

                    send f session.id "try"

                    do!
                        eventually
                            (fun () ->
                                f.Bodies session.id
                                |> List.exists (function
                                    | MessageBody.Notice reason -> reason.Contains("00:01:01")
                                    | _ -> false))
                            "cooldown notice"

                    Expect.equal f.model.Requests.Length 1 "one provider request"

                    Expect.isFalse
                        (f.events
                         |> Seq.exists (function
                             | Event.Retry _ -> true
                             | _ -> false))
                        "no early retry scheduled"
                }

            testCaseTask "turn settlement can publish and query scheduling state with all 128 admission slots occupied"
            <| fun () ->
                task {
                    let mutable inspect = ignore
                    let checkedPublication = signal ()

                    use f =
                        fixture (fun c ->
                            let publish event =
                                c.publish event

                                match event with
                                | Event.SessionChanged _ -> inspect ()
                                | _ -> ()

                            { c with publish = publish })

                    let session = createdIn f (settings PermissionMode.Ask)
                    let runtime = f.host.Runtime
                    let admission = runtime.Owner.AdmissionWriter

                    inspect <-
                        fun () ->
                            if not checkedPublication.Task.IsCompleted then
                                for _ in 1..128 do
                                    Expect.isTrue
                                        (admission.TryWrite ignore)
                                        "fill ordinary admission without waking its reader"

                                Expect.isFalse (admission.TryWrite ignore) "ordinary lane is full"

                                Expect.isFalse (f.host.IsStepping session.id) "publication observes the released step"

                                checkedPublication.SetResult()

                    f.model.Reply(fun _ -> turn "side reply" [])
                    let result = f.host.SideQuestion(session.id, "question", CancellationToken.None)

                    try
                        do! checkedPublication.Task.WaitAsync(TimeSpan.FromSeconds 3.)
                    finally
                        runtime.Owner.Settle ignore

                    let! answer = result.WaitAsync within
                    Expect.isOk answer "the entire step and its tracked worker settle"
                    do! settle f
                }

            testCaseTask "ordinary submission drives a full admission lane without a prior wake"
            <| fun () ->
                task {
                    let owner = ScheduleOwner()
                    let admitted = ResizeArray<int>()

                    try
                        for index in 1..128 do
                            Expect.isTrue (owner.AdmissionWriter.TryWrite(fun () -> admitted.Add index)) "fill the lane"

                        Expect.isFalse (owner.AdmissionWriter.TryWrite ignore) "ordinary admission remains bounded"

                        let! observed =
                            Task.Run(fun () -> owner.ReadOrChange(fun () -> List.ofSeq admitted)).WaitAsync within

                        Expect.equal observed [ 1..128 ] "the submitting caller drives all earlier admissions in order"
                    finally
                        owner.Complete()
                }

            testCaseTask "full admission and settlement callers race with owner completion"
            <| fun () ->
                task {
                    let owner = ScheduleOwner()
                    let inReader = signal ()
                    use releaseReader = new ManualResetEventSlim()
                    use ready = new CountdownEvent(9)
                    use start = new ManualResetEventSlim()
                    let admitted = ResizeArray<int>()
                    let executed = ResizeArray<int>()

                    let dedicated action =
                        Task.Factory.StartNew(
                            Func<_>(action),
                            CancellationToken.None,
                            TaskCreationOptions.LongRunning,
                            TaskScheduler.Default
                        )

                    let reader =
                        dedicated (fun () ->
                            owner.Settle(fun () ->
                                inReader.SetResult()

                                if not (releaseReader.Wait within) then
                                    failtest "reader was not released"))

                    let compete action =
                        dedicated (fun () ->
                            ready.Signal() |> ignore

                            if not (start.Wait within) then
                                failtest "competitors were not released"

                            action ())

                    let mutable callers = [||]
                    let mutable shutdown = Task.FromResult()

                    try
                        do! inReader.Task.WaitAsync within

                        for index in 1..128 do
                            Expect.isTrue
                                (owner.AdmissionWriter.TryWrite(fun () -> admitted.Add index))
                                "fill admission"

                        Expect.isFalse (owner.AdmissionWriter.TryWrite ignore) "ordinary lane stays bounded"

                        callers <-
                            Array.init 8 (fun index ->
                                compete (fun () ->
                                    let change () =
                                        executed.Add index
                                        index

                                    try
                                        if index % 2 = 0 then
                                            Some(owner.ReadOrChange change)
                                        else
                                            Some(owner.Settle change)
                                    with :? ChannelClosedException ->
                                        None))

                        shutdown <- compete owner.Complete
                        Expect.isTrue (ready.Wait within) "all dedicated competitors are ready"
                        start.Set()
                    finally
                        start.Set()
                        releaseReader.Set()

                    let! accepted = Task.WhenAll(callers).WaitAsync within
                    do! Task.WhenAll(reader :> Task, shutdown :> Task).WaitAsync within
                    owner.Complete()

                    Expect.sequenceEqual admitted [ 1..128 ] "completion drains every admitted command in order"

                    Expect.sequenceEqual
                        (Seq.sort executed)
                        (accepted |> Array.choose id)
                        "each successful command runs exactly once"

                    Expect.throwsT<ChannelClosedException>
                        (fun () -> owner.ReadOrChange ignore)
                        "ordinary late calls see the sealed lane"

                    Expect.throwsT<ChannelClosedException>
                        (fun () -> owner.Settle ignore)
                        "settlement context survives disposal and sees the sealed lane"
                }

            testCaseTask "shutdown seals admission before a blocked cancellation callback and after disposal"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f (settings PermissionMode.Ask)
                    let g = GroupId "sealed"
                    f.host.CreateGroup(g, "before", []) |> Result.defaultWith failtest |> ignore
                    let ready, canceling = signal (), signal ()
                    use release = new ManualResetEventSlim()

                    f.model.ReplyAsync(fun _ ct ->
                        task {
                            use _registration =
                                ct.Register(fun () ->
                                    canceling.TrySetResult() |> ignore
                                    release.Wait(within) |> ignore)

                            ready.SetResult()

                            do! canceling.Task
                            ct.ThrowIfCancellationRequested()

                            return turn "unreachable" []
                        })

                    send f s.id "start"
                    do! ready.Task.WaitAsync within
                    let shutdown = Task.Run(fun () -> (f.host :> IDisposable).Dispose())

                    let rejected () =
                        let receipt = { id = "late"; digest = "digest" }
                        Expect.isError (f.host.Send(s.id, [ Part.Text "late" ], receipt)) "no queue admission"

                        Expect.isError
                            (f.host.SendContext(s.id, Source.System "test", [ Part.Text "late" ]))
                            "no context write"

                        Expect.isError (f.host.CreateSession(f.store, settings PermissionMode.Ask)) "no new roots"
                        Expect.isError (f.host.PostGroupMessage(g, "late", GroupDispatch.NoteOnly)) "no post"

                        Expect.throwsT<ObjectDisposedException>
                            (fun () -> f.host.SetBudget(s.id, Some 1L))
                            "late budget change is rejected"

                        Expect.isNone (f.store.Session s.id).Value.budget "no budget write"
                        Expect.isNone (f.store.Received(s.id, receipt.id)) "no orphan client receipt"
                        Expect.isFalse (f.store.HasQueued s.id) "no orphan queued input"

                    try
                        do! canceling.Task.WaitAsync within
                        rejected ()
                    finally
                        release.Set()

                    do! shutdown.WaitAsync within
                    rejected ()
                }

            testCaseTask "interrupt leaves cancellation callbacks outside scheduling and drains them before release"
            <| fun () ->
                task {
                    use f = fixture id
                    let session = createdIn f (settings PermissionMode.Ask)
                    let ready, callbackEntered, finishModel = signal (), signal (), signal ()
                    use releaseCallback = new ManualResetEventSlim()

                    f.model.ReplyAsync(fun _ token ->
                        task {
                            // Leave the registration with the operation so its worker can settle first.
                            token.Register(fun () ->
                                callbackEntered.SetResult()
                                releaseCallback.Wait(within) |> ignore)
                            |> ignore

                            ready.SetResult()
                            do! finishModel.Task
                            token.ThrowIfCancellationRequested()
                            return turn "unreachable" []
                        })

                    send f session.id "start"
                    do! ready.Task.WaitAsync within

                    try
                        let interrupt = Task.Run(fun () -> f.host.Interrupt session.id)
                        do! callbackEntered.Task.WaitAsync within
                        do! interrupt.WaitAsync within
                        finishModel.SetResult()

                        let! settled = whenStepsIdle f.host f.store within
                        Expect.isTrue settled "the interrupted step settled while the callback was held"

                        let! idle = f.host.WhenIdle TimeSpan.Zero
                        Expect.isFalse idle "the host retains the worker while cancellation owns the token"
                    finally
                        finishModel.TrySetResult() |> ignore
                        releaseCallback.Set()

                    let! idle = f.host.WhenIdle within
                    Expect.isTrue idle "releasing the callback releases the worker"
                }

            testCaseTask "a timed-out disposal leaves one shutdown completion for the host's owner"
            <| fun () ->
                task {
                    let directory = Directory.CreateTempSubdirectory("galatea-shutdown-")

                    try
                        use store = Store.Open directory.FullName
                        let model = FakeModel()
                        let config = HostConfig.defaults store (fun _ -> model.Adapter) []

                        use host =
                            Host.Start(store, config, shutdownDrainWait = TimeSpan.FromMilliseconds 20.)

                        let session =
                            host.CreateSession(store, settings PermissionMode.Ask)
                            |> Result.defaultWith failtest

                        let entered, cancelled, release = signal (), signal (), signal ()

                        model.ReplyAsync(fun _ token ->
                            task {
                                use _registration = token.Register(fun () -> cancelled.SetResult())
                                entered.SetResult()
                                do! release.Task
                                token.ThrowIfCancellationRequested()
                                return turn "unreachable" []
                            })

                        host.Send(session.id, [ Part.Text "start" ])
                        |> Result.defaultWith failtest
                        |> ignore

                        do! entered.Task.WaitAsync within

                        do!
                            withAsyncCleanup
                                (fun () ->
                                    task {
                                        let disposing = Task.Run(fun () -> (host :> IDisposable).Dispose())
                                        do! cancelled.Task.WaitAsync within
                                        do! disposing.WaitAsync within
                                        let completion = host.ShutdownAsync()

                                        Expect.isFalse
                                            completion.IsCompleted
                                            "disposal timed out while the worker is held"

                                        Expect.isTrue
                                            (obj.ReferenceEquals(completion, host.ShutdownAsync()))
                                            "one completion"

                                        let asyncDispose = (host :> IAsyncDisposable).DisposeAsync().AsTask()

                                        Expect.isTrue
                                            (Object.ReferenceEquals(completion, asyncDispose))
                                            "async callers join the same shutdown"

                                        (host :> IDisposable).Dispose()
                                    })
                                (fun () ->
                                    task {
                                        release.SetResult()
                                        do! host.ShutdownAsync().WaitAsync within
                                    })

                        Expect.isTrue host.Runtime.Stopped "completion includes release of the scheduling owner"
                    finally
                        directory.Delete true
                }

            testCaseTask "permission persistence leaves other Sessions responsive and fences closure"
            <| fun () ->
                task {
                    for interrupt in [ false; true ] do
                        use f = fixture id
                        let session = createdIn f (settings PermissionMode.Ask)
                        f.model.Reply(fun _ -> turn "permission" [ call "permission" "run" "make" ])
                        send f session.id "run"
                        do! settle f
                        let prompt = f.store.Tasks session.id |> List.exactlyOne

                        let entered =
                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        use release = new ManualResetEventSlim()

                        let answering =
                            Task.Run(fun () ->
                                f.host.Answer(
                                    prompt.id,
                                    true,
                                    beforeApprove =
                                        (fun () ->
                                            entered.SetResult()

                                            if not (release.Wait within) then
                                                failtest "persistence was not released"

                                            Error "save failed")
                                ))

                        let mutable closing: Task option = None

                        try
                            do! entered.Task.WaitAsync within

                            let other =
                                Task.Run(fun () -> f.host.CreateSession(f.store, settings PermissionMode.Ask))

                            let! created = other.WaitAsync(TimeSpan.FromSeconds 2.)
                            Expect.isOk created "another Session does not wait for disk I/O"

                            let started =
                                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            let close =
                                Task.Run(fun () ->
                                    started.SetResult()

                                    if interrupt then
                                        f.host.Interrupt session.id
                                    else
                                        f.host.Close session.id)

                            closing <- Some close
                            do! started.Task.WaitAsync within
                            do! Task.Delay 50

                            Expect.isFalse close.IsCompleted "closure cannot invalidate the permission during save"

                            Expect.equal
                                (f.store.Task prompt.id).Value.state
                                prompt.state
                                "failed persistence has not approved the task"
                        finally
                            release.Set()

                        let! answered = answering.WaitAsync within
                        Expect.equal answered (Error "save failed") "the failure stays an expected refusal"

                        for close in Option.toList closing do
                            do! close.WaitAsync within
                }

            testCaseTask "admission failure cannot invalidate a permission while its rules are saving"
            <| fun () ->
                task {
                    let targetEntered =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let saving =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    use failTarget = new ManualResetEventSlim()
                    use finishSave = new ManualResetEventSlim()

                    let broken =
                        { tool "broken" ToolKind.Read TimeSpan.Zero (fun _ _ -> failtest "broken tool cannot run") with
                            target =
                                fun _ _ ->
                                    targetEntered.SetResult()

                                    if not (failTarget.Wait within) then
                                        failtest "target was not released"

                                    invalidOp "broken target"
                        }

                    use f =
                        fixture (fun config ->
                            { config with
                                toolSnapshot =
                                    fun () ->
                                        { config.toolSnapshot () with
                                            adapters = (config.toolSnapshot ()).adapters @ [ broken ]
                                        }
                            })

                    let selected = settings PermissionMode.Ask

                    let session =
                        createdIn
                            f
                            { selected with
                                tools = selected.tools.Add "broken"
                            }

                    f.model.Reply(fun _ -> turn "admit" [ call "permission" "run" "make"; call "broken" "broken" "{}" ])

                    send f session.id "start"
                    do! targetEntered.Task.WaitAsync within
                    let prompt = f.store.Tasks session.id |> List.exactlyOne

                    let answering =
                        Task.Run(fun () ->
                            f.host.Answer(
                                prompt.id,
                                true,
                                beforeApprove =
                                    (fun () ->
                                        saving.SetResult()

                                        if not (finishSave.Wait within) then
                                            failtest "save was not released"

                                        Error "save failed")
                            ))

                    try
                        do! saving.Task.WaitAsync within
                        failTarget.Set()
                        do! Task.Delay 50

                        let! other =
                            Task
                                .Run(fun () -> f.host.CreateSession(f.store, selected))
                                .WaitAsync(TimeSpan.FromSeconds 2.)

                        Expect.isOk
                            other
                            "admission cleanup does not hold the scheduling gate while waiting for persistence"

                        Expect.equal
                            (f.store.Task prompt.id).Value.state
                            prompt.state
                            "the permission stays valid through persistence"
                    finally
                        failTarget.Set()
                        finishSave.Set()

                    let! answered = answering.WaitAsync within
                    Expect.equal answered (Error "save failed") "persistence failure is returned"
                    do! settle f

                    Expect.equal
                        (f.store.Task prompt.id).Value.state
                        (TaskState.Done Outcome.Cancelled)
                        "cleanup cancels the uncommitted prompt after persistence finishes"
                }

            testCaseTask "a background shell returns a handle before later batches and notifies on completion"
            <| fun () ->
                task {
                    let entered =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let release =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let shell =
                        { tool "shell" ToolKind.Shell within (fun _ cancellation ->
                              task {
                                  entered.SetResult()
                                  do! release.Task.WaitAsync cancellation
                                  return Outcome.Returned [ Part.Text "shell finished" ]
                              }) with
                            inlineWait =
                                fun arguments ->
                                    if arguments = """{"background":true}""" then
                                        ToolInlineWait.Background
                                    else
                                        toolWait within
                        }

                    let follow =
                        tool "follow" ToolKind.Edit within (fun _ _ ->
                            Task.FromResult(Outcome.Returned [ Part.Text "follow finished" ]))

                    use f =
                        fixture (fun config ->
                            { config with
                                toolSnapshot =
                                    fun () ->
                                        { config.toolSnapshot () with
                                            adapters = [ shell; follow ]
                                        }
                            })

                    let session =
                        createdIn
                            f
                            { settings PermissionMode.Bypass with
                                tools = Set.ofList [ "shell"; "follow" ]
                            }

                    f.model.Reply(fun _ ->
                        turn "work" [ call "first" "shell" """{"background":true}"""; call "second" "follow" "{}" ])

                    f.model.Reply(fun _ -> turn "waiting" [])
                    send f session.id "go"

                    let! idle = whenStepsIdle f.host f.store within
                    Expect.isTrue idle "both batches answer while the shell is still blocked"
                    do! entered.Task.WaitAsync within

                    let record =
                        f.store.Tasks session.id |> List.find (fun task -> task.callId = "first")

                    Expect.equal record.state (TaskState.Active ActiveTaskState.Running) "the shell keeps running"
                    let bodies = f.Bodies session.id

                    Expect.isTrue
                        (hasResult "first" ((=) (TaskReply.Started(record.id, record.output))) bodies)
                        "first call returns a handle"

                    Expect.isTrue
                        (hasResult
                            "second"
                            ((=) (TaskReply.Finished(Outcome.Returned [ Part.Text "follow finished" ])))
                            bodies)
                        "the next batch finishes before the shell"

                    f.model.Reply(fun _ -> turn "done" [])
                    release.SetResult()
                    do! settle f

                    Expect.equal
                        (notifications (f.Bodies session.id) |> List.map fst)
                        [ record.id ]
                        "one completion notification"
                }
        ]
