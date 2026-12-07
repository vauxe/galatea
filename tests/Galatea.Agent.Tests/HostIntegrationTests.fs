module internal Galatea.Agent.HostIntegrationTests

open System
open System.IO
open System.Threading.Tasks
open Expecto
open Galatea.Agent
open Galatea.TestSupport
open HostTestSupport

let tests =
    testList
        "integration"
        [
            testCaseTask "idle waits handle zero and expiring budgets and can wait again"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f (settings PermissionMode.Ask)
                    let! idleBefore = f.host.WhenIdle TimeSpan.Zero
                    Expect.isTrue idleBefore "a zero timeout checks an idle host"

                    f.model.Block()
                    send f s.id "block a step"
                    do! eventually (fun () -> not f.model.Requests.IsEmpty) "the model step started"

                    for timeout in
                        [
                            TimeSpan.Zero
                            TimeSpan.FromTicks(-1L)
                            TimeSpan.FromTicks(1L)
                            TimeSpan.FromMilliseconds 10.
                        ] do
                        let! idle = f.host.WhenIdle timeout
                        let! stepsIdle = whenStepsIdle f.host f.store timeout
                        Expect.isFalse idle "the host still has work at the deadline"
                        Expect.isFalse stepsIdle "a step is still in flight at the deadline"

                    let first = whenStepsIdle f.host f.store within
                    let second = whenStepsIdle f.host f.store within
                    f.host.Interrupt s.id
                    let! steps = Task.WhenAll [ first; second ]
                    Expect.equal steps [| true; true |] "all waiters observe the step end"
                    do! settle f

                    f.model.Reply(fun _ -> turn "starting" [ call "slow" "slow" "" ])
                    f.model.Reply(fun _ -> turn "step finished" [])
                    f.model.Reply(fun _ -> turn "task finished" [])
                    send f s.id "start a background task"

                    let! stepsIdle = whenStepsIdle f.host f.store within
                    let! idle = f.host.WhenIdle TimeSpan.Zero
                    Expect.isTrue stepsIdle "a later step gets its own completion signal"
                    Expect.isFalse idle "the background task is still running"
                    f.release.SetResult()
                    do! settle f
                }

            testCaseTask "startup settles interrupted tasks across Sessions without replay"
            <| fun () ->
                task {
                    let directory =
                        Path.Combine(Path.GetTempPath(), "galatea-recovery-" + Guid.NewGuid().ToString("N"))

                    try
                        let started, waiting, pending, sessions =
                            use store = Store.Open directory

                            let create () =
                                store.CreateSession(
                                    settings PermissionMode.Ask,
                                    SessionLineage.Root None,
                                    None,
                                    DateTimeOffset.UtcNow
                                )
                                |> Result.defaultWith failtest

                            let first, second = create (), create ()
                            let running = call "running" "shell" "{}"
                            let permission = call "permission" "shell" "{}"
                            let queued = call "queued" "shell" "{}"
                            let now = DateTimeOffset.UtcNow

                            let firstTurn =
                                store.Append(first.id, MessageBody.Assistant(turn "go" [ running; permission ]), now)

                            let secondTurn =
                                store.Append(second.id, MessageBody.Assistant(turn "go" [ queued ]), now)

                            let started =
                                store.CreateTask(
                                    first.id,
                                    running,
                                    (TaskState.Active ActiveTaskState.Running),
                                    firstTurn.message.id
                                )

                            let waiting =
                                store.CreateTask(
                                    first.id,
                                    permission,
                                    (TaskState.Active(ActiveTaskState.WaitingForPermission(Some directory))),
                                    firstTurn.message.id
                                )

                            let pending =
                                store.CreateTask(
                                    second.id,
                                    queued,
                                    (TaskState.Active ActiveTaskState.Pending),
                                    secondTurn.message.id
                                )

                            started, waiting, pending, [ first.id; second.id ]

                        let fake = FakeModel()

                        let adapter =
                            tool "shell" ToolKind.External within (fun _ _ -> failtest "recovery replayed a tool")

                        let snapshot () =
                            use store = Store.Open directory
                            let config = HostConfig.defaults store (fun _ -> fake.Adapter) [ adapter ]
                            StartupRecovery.run store (config.clock ()) ignore
                            use host = Host.Start(store, config)
                            Expect.isFalse (host.Busy()) "startup returns with interrupted work settled"

                            let read (task: TaskRecord) =
                                store.Task task.id |> Option.get |> _.state

                            Expect.equal
                                (read started)
                                (TaskState.Done(Outcome.Unknown Recovery.interrupted))
                                "running effect"

                            Expect.equal (read waiting) (TaskState.Done Outcome.Cancelled) "waiting for permission"

                            Expect.equal (read pending) (TaskState.Done Outcome.Cancelled) "pending effect"
                            sessions |> List.map store.Path

                        let paths = snapshot ()
                        Expect.equal (snapshot ()) paths "the next startup does not add another result"
                        Expect.isEmpty fake.Requests "startup does not replay model requests"
                    finally
                        if Directory.Exists directory then
                            Directory.Delete(directory, true)
                }
        ]
