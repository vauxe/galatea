module Galatea.App.HostLifecycleTests

open System
open System.Threading
open System.Threading.Tasks
open Expecto

let private runLifecycle scheduler transport busy cleanup token =
    AgentHost.runLifecycle scheduler (fun _ cancellation -> transport cancellation) busy cleanup token

let tests =
    testList
        "host lifecycle"
        [ testList
              "unit"
              [ testCase "canceled mount adoption retains cleanup ownership"
                <| fun () ->
                    use cancellation = new CancellationTokenSource()
                    let resources = ResizeArray<string * (unit -> unit)>()
                    let mutable closed = 0

                    let mount =
                        { registrations = []
                          close = fun () -> Interlocked.Increment(&closed) |> ignore }

                    cancellation.Cancel()

                    Expect.throwsT<OperationCanceledException>
                        (fun () -> AgentHost.registerMount resources cancellation.Token "fixture" mount)
                        "cancellation stops startup after adoption"

                    let failures =
                        ResourceCleanup.close (TimeSpan.FromSeconds 2.) (List.ofSeq resources)
                        |> fun task -> task.GetAwaiter().GetResult()

                    Expect.isEmpty failures "adopted mount closes successfully"
                    Expect.equal closed 1 "successful acquisition has exactly one cleanup owner"
                testCase "resource cleanup observes all owners and keeps primary failures"
                <| fun () ->
                    let mutable failedObservations = 0
                    let mutable goodObservations = 0

                    let resources =
                        [ "failed",
                          (fun () ->
                              Interlocked.Increment(&failedObservations) |> ignore
                              invalidOp "close failed")
                          "good", (fun () -> Interlocked.Increment(&goodObservations) |> ignore) ]

                    let failures =
                        ResourceCleanup.close ResourceCleanup.timeout resources
                        |> fun work -> work.WaitAsync(TimeSpan.FromSeconds 10.).GetAwaiter().GetResult()

                    Expect.equal failedObservations 1 "failed owner is observed once"
                    Expect.equal goodObservations 1 "failure does not skip another owner"
                    Expect.equal failures [ "failed: close failed" ] "cleanup failure retains its source"

                    Expect.equal
                        (ResourceCleanup.combine (Error "startup failed") failures)
                        (Error "startup failed\nfailed: close failed")
                        "cleanup preserves the primary failure"
                testCase "resource cleanup reports unfinished owners without blocking independent cleanup"
                <| fun () ->
                    use release = new ManualResetEventSlim(false)
                    use ended = new ManualResetEventSlim(false)
                    use good = new ManualResetEventSlim(false)

                    let resources =
                        [ "waiting",
                          (fun () ->
                              try
                                  release.Wait()
                              finally
                                  ended.Set())
                          "good", (fun () -> good.Set()) ]

                    try
                        let failures =
                            ResourceCleanup.close (TimeSpan.FromMilliseconds 50.) resources
                            |> fun work -> work.WaitAsync(TimeSpan.FromSeconds 10.).GetAwaiter().GetResult()

                        Expect.isTrue (good.Wait(TimeSpan.FromSeconds 5.)) "blocked cleanup does not skip another owner"

                        Expect.isTrue
                            (failures
                             |> List.exists (fun text -> text.Contains("waiting: cleanup did not finish")))
                            "unfinished ownership remains explicit"

                    finally
                        release.Set()
                        Expect.isTrue (ended.Wait(TimeSpan.FromSeconds 5.)) "controlled closer exits"
                testCase "failed or prematurely stopped startup never accepts clients"
                <| fun () ->
                    for start in
                        [ (fun (_: CancellationToken) ->
                              Task.FromException<unit>(InvalidOperationException "recovery failed"))
                          (fun _ -> raise (InvalidOperationException "synchronous recovery failed"))
                          (fun _ -> Task.FromResult()) ] do
                        let mutable accepting = false

                        let result =
                            runLifecycle
                                start
                                (fun _ ->
                                    accepting <- true
                                    Task.FromResult())
                                (fun () -> false)
                                ignore
                                CancellationToken.None
                            |> fun work -> work.WaitAsync(TimeSpan.FromSeconds 2.).GetAwaiter().GetResult()

                        Expect.isError result "startup failure is reported"
                        Expect.isFalse accepting "transport cannot announce readiness after failed recovery"
                testCase "scheduler failure stops and joins its transport before final cleanup"
                <| fun () ->
                    let scheduler =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let cancelled =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let release =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let mutable joined = false
                    let mutable cleanups = 0
                    let mutable cleanedAfterJoin = false

                    let host =
                        runLifecycle
                            (fun _ -> scheduler.Task)
                            (fun token ->
                                task {
                                    scheduler.SetException(InvalidOperationException "scheduler failed")

                                    try
                                        do! Task.Delay(Timeout.Infinite, token)
                                    with :? OperationCanceledException as failure ->
                                        cancelled.SetResult()
                                        do! release.Task
                                        joined <- true
                                        raise failure
                                })
                            (fun () -> false)
                            (fun () ->
                                cleanups <- cleanups + 1

                                if cleanups = 2 then
                                    cleanedAfterJoin <- joined)
                            CancellationToken.None

                    cancelled.Task.WaitAsync(TimeSpan.FromSeconds 2.).GetAwaiter().GetResult()
                    Expect.isFalse host.IsCompleted "stopping waits for transport cleanup"
                    release.SetResult()
                    let result = host.WaitAsync(TimeSpan.FromSeconds 2.).GetAwaiter().GetResult()
                    Expect.equal result (Error "scheduler failed") "the scheduler failure remains the primary error"
                    Expect.equal cleanups 2 "history cleanup runs before startup and after joined shutdown"
                    Expect.isTrue cleanedAfterJoin "transport cleanup completed before host cleanup"
                testCase "transport startup failure still joins the started scheduler"
                <| fun () ->
                    let mutable joined = false

                    let result =
                        runLifecycle
                            (fun token ->
                                task {
                                    try
                                        do! Task.Delay(Timeout.Infinite, token)
                                    with :? OperationCanceledException ->
                                        ()

                                    joined <- true
                                })
                            (fun _ -> raise (InvalidOperationException "transport startup failed"))
                            (fun () -> false)
                            ignore
                            CancellationToken.None
                        |> fun work -> work.WaitAsync(TimeSpan.FromSeconds 2.).GetAwaiter().GetResult()

                    Expect.equal result (Error "transport startup failed") "synchronous transport failure is preserved"
                    Expect.isTrue joined "scheduler drainage finishes before the host returns"
                testCase "stdio EOF waits for busy work and cancellation failures cannot skip scheduler join"
                <| fun () ->
                    for throwingCancellation, cancelledDrain in [ false, false; true, false; false, true ] do
                        let mutable busy = 1
                        let mutable joined = false

                        let host =
                            runLifecycle
                                (fun token ->
                                    task {
                                        use _callback =
                                            token.Register(fun () ->
                                                if throwingCancellation then
                                                    raise (InvalidOperationException "cancel callback failed"))

                                        try
                                            do! Task.Delay(Timeout.Infinite, token)
                                        with :? OperationCanceledException ->
                                            ()

                                        joined <- true

                                        if cancelledDrain then
                                            raise (OperationCanceledException("Drain cancellation failed", token))
                                    })
                                (fun _ -> Task.FromResult())
                                (fun () -> Volatile.Read(&busy) = 1)
                                ignore
                                CancellationToken.None

                        Expect.isFalse host.IsCompleted "EOF does not discard immediately executable work"
                        Interlocked.Exchange(&busy, 0) |> ignore
                        let result = host.WaitAsync(TimeSpan.FromSeconds 2.).GetAwaiter().GetResult()

                        if throwingCancellation || cancelledDrain then
                            Expect.isError result "cancellation callback or Drain failure remains visible"
                        else
                            Expect.equal result (Ok()) "EOF ends once immediate work finishes"

                        Expect.isTrue joined "Run drainage is joined even after cancellation throws"
                testCase "external host stop succeeds without hiding scheduler failures"
                <| fun () ->
                    for schedulerFailure in [ None; Some "fault"; Some "cancellation" ] do
                        use stop = new CancellationTokenSource()
                        let mutable schedulerJoined = false
                        let mutable transportJoined = false

                        let host =
                            runLifecycle
                                (fun token ->
                                    task {
                                        try
                                            do! Task.Delay(Timeout.Infinite, token)
                                        with :? OperationCanceledException ->
                                            ()

                                        schedulerJoined <- true

                                        match schedulerFailure with
                                        | Some "fault" -> raise (InvalidOperationException "scheduler stop failed")
                                        | Some "cancellation" ->
                                            raise (OperationCanceledException("Drain cancellation failed", token))
                                        | _ -> ()
                                    })
                                (fun token ->
                                    task {
                                        try
                                            do! Task.Delay(Timeout.Infinite, token)
                                        finally
                                            transportJoined <- true
                                    })
                                (fun () -> false)
                                ignore
                                stop.Token

                        stop.Cancel()
                        let result = host.WaitAsync(TimeSpan.FromSeconds 2.).GetAwaiter().GetResult()

                        match schedulerFailure with
                        | None -> Expect.equal result (Ok()) "orderly external stop is successful"
                        | Some "fault" ->
                            Expect.equal
                                result
                                (Error "scheduler stop failed")
                                "real Run failure survives concurrent external stop"
                        | _ ->
                            Expect.isError
                                result
                                "Run cancellation from recovery or Drain is not normalized by the host"

                        Expect.isTrue schedulerJoined "scheduler drainage finishes before return"
                        Expect.isTrue transportJoined "transport shutdown finishes before return"
                testCase "a pre-cancelled host never starts accepting clients"
                <| fun () ->
                    use stop = new CancellationTokenSource()
                    stop.Cancel()
                    let mutable accepting = false

                    let result =
                        runLifecycle
                            (fun _ -> Task.FromResult())
                            (fun _ ->
                                accepting <- true
                                Task.FromResult())
                            (fun () -> false)
                            ignore
                            stop.Token
                        |> fun work -> work.WaitAsync(TimeSpan.FromSeconds 2.).GetAwaiter().GetResult()

                    Expect.equal result (Ok()) "already requested shutdown is not an unexpected scheduler exit"
                    Expect.isFalse accepting "pre-cancellation cannot report readiness" ] ]
