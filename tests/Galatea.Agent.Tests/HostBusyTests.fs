module internal Galatea.Agent.HostBusyTests

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Agent
open Galatea.TestSupport
open HostTestSupport

let tests =
    testList
        "busy/e2e"
        [
            testCaseTask "an active model step keeps the host busy without a task"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f (settings PermissionMode.Ask)
                    Expect.isFalse (f.host.Busy()) "an empty host is idle"
                    f.model.Block()
                    send f s.id "block a step"
                    do! eventually (fun () -> not f.model.Requests.IsEmpty) "the model step started"
                    Expect.isEmpty (f.store.Tasks s.id) "the step has not called any tools"
                    Expect.isTrue (f.host.Busy()) "the active step keeps the host busy"
                    f.host.Interrupt s.id
                    do! settle f
                    Expect.isFalse (f.host.Busy()) "interruption ends the step"
                }
            testCaseTask "a rewind awaiting publication is busy and has cleared the Session counters"
            <| fun () ->
                task {
                    let entered = signal ()
                    use release = new ManualResetEventSlim()

                    let mutable rewinding = None

                    use f =
                        fixture (fun config ->
                            { config with
                                publish =
                                    fun event ->
                                        config.publish event

                                        match event with
                                        | Event.SessionChanged id when rewinding = Some id ->
                                            entered.SetResult()
                                            Expect.isTrue (release.Wait within) "rewind publication released"
                                        | _ -> ()
                            })

                    let session = createdIn f (settings PermissionMode.Ask)
                    f.host.Runtime.ModelStepped session.id
                    f.host.Runtime.IncrementStopBlocks session.id
                    f.host.Runtime.RecordToolOutcome(session.id, Outcome.Failed "fixture")
                    Expect.equal (f.host.SessionMetrics session.id) (1, 1) "established metrics"

                    rewinding <- Some session.id

                    let rewind =
                        Task.Factory
                            .StartNew(
                                Func<Task<Result<unit, string>>>(fun () -> f.host.Rewind(session.id, None)),
                                CancellationToken.None,
                                TaskCreationOptions.LongRunning,
                                TaskScheduler.Default
                            )
                            .Unwrap()

                    try
                        do! entered.Task.WaitAsync within
                        Expect.isTrue (f.host.Busy()) "pending lifecycle counts even when no worker or task exists"
                        Expect.equal (f.host.SessionMetrics session.id) (0, 0) "rewind cleared Session metrics"
                        Expect.equal (f.host.Runtime.StopBlocks session.id) 0 "rewind cleared stop blocks"
                        Expect.isFalse (f.host.Runtime.IsIdle session.id) "session stays reserved through publication"
                    finally
                        release.Set()

                    let! finished = rewind.WaitAsync within
                    Expect.isOk finished "rewind completed"
                    Expect.isFalse (f.host.Busy()) "the last lifecycle reservation was released"
                }
        ]
