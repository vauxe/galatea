module Galatea.App.HostLifecycleTests

open System
open System.IO
open System.Text.Json
open Galatea.App.Fixtures
open System.Threading
open System.Threading.Tasks
open Expecto

/// A transport that returns normally serves its client successfully.
let private runLifecycle scheduler (transport: CancellationToken -> Task<unit>) busy cleanup token =
    AgentHost.runLifecycle
        scheduler
        (fun _ cancellation ->
            task {
                do! transport cancellation
                return Ok()
            })
        busy
        cleanup
        token

let private tcs () =
    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

let tests =
    testList
        "host lifecycle"
        [ testList
              "unit"
              [ for name, config, reason in
                    [ "invalid configuration", "{}", "$.model is required"
                      "missing selected plugin",
                      """{"model":{"kind":"stub"},"plugins":["missing"]}""",
                      "Invalid plugin directory"
                      "unavailable tool policy",
                      """{"model":{"kind":"stub"},"tools":{"authorization":{"unavailable":"allow"}}}""",
                      "Authorization policy names an unavailable tool"
                      "required MCP credential",
                      sprintf
                          """{"model":{"kind":"stub"},"mcp":[{"prefix":"required","required":true,"url":"https://example.test/mcp","auth":{"file":%s}}]}"""
                          (JsonSerializer.Serialize(
                              Path.Combine(
                                  Path.GetTempPath(),
                                  "galatea-missing-credential-" + Guid.NewGuid().ToString("N")
                              )
                          )),
                      "Required MCP required" ] do
                    testCaseTask (name + " returns a startup refusal before accepting clients")
                    <| fun () ->
                        withDirectory "galatea-startup-refusal-" (fun directory ->
                            task {
                                AgentDirectory.initialize directory
                                File.WriteAllText(Path.Combine(directory, "config.json"), config)
                                let mutable clientStarted = false
                                use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                                let! outcome =
                                    AgentHost.standalone
                                        directory
                                        (fun _ ->
                                            InProcessTransport.create (fun _ _ _ ->
                                                clientStarted <- true
                                                Task.FromResult(Ok())))
                                        stop.Token

                                match outcome with
                                | Error detail ->
                                    Expect.stringContains detail reason "startup keeps the expected diagnostic"
                                | Ok _ -> failtest "Invalid startup configuration was accepted."

                                Expect.isFalse clientStarted "startup refusal does not start client work"
                            })
                testCaseTask "canceled mount adoption retains cleanup ownership" (fun () ->
                    task {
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

                        let! failures = ResourceCleanup.close (TimeSpan.FromSeconds 2.) (List.ofSeq resources)
                        Expect.isEmpty failures "adopted mount closes successfully"
                        Expect.equal closed 1 "successful acquisition has exactly one cleanup owner"
                    })
                testCaseTask "resource cleanup observes all owners and keeps primary failures" (fun () ->
                    task {
                        let mutable failedObservations = 0
                        let mutable goodObservations = 0

                        let resources =
                            [ "failed",
                              (fun () ->
                                  Interlocked.Increment(&failedObservations) |> ignore
                                  invalidOp "close failed")
                              "good", (fun () -> Interlocked.Increment(&goodObservations) |> ignore) ]

                        let! failures =
                            (ResourceCleanup.close ResourceCleanup.timeout resources)
                                .WaitAsync(TimeSpan.FromSeconds 10.)

                        Expect.equal failedObservations 1 "failed owner is observed once"
                        Expect.equal goodObservations 1 "failure does not skip another owner"
                        Expect.equal failures [ "failed: close failed" ] "cleanup failure retains its source"

                        Expect.equal
                            (ResourceCleanup.combine (Error "startup failed") failures)
                            (Error "startup failed\nfailed: close failed")
                            "cleanup preserves the primary failure"
                    })
                testCaseTask
                    "resource cleanup reports unfinished owners without blocking independent cleanup"
                    (fun () ->
                        task {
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

                            do!
                                Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! failures =
                                                (ResourceCleanup.close (TimeSpan.FromMilliseconds 50.) resources)
                                                    .WaitAsync(TimeSpan.FromSeconds 10.)

                                            let! signalled =
                                                Galatea.TestSupport.TestWait.ForSignal(
                                                    good.WaitHandle,
                                                    TimeSpan.FromSeconds 5.
                                                )

                                            Expect.isTrue signalled "blocked cleanup does not skip another owner"

                                            Expect.isTrue
                                                (failures
                                                 |> List.exists (fun text ->
                                                     text.Contains "waiting: cleanup did not finish"))
                                                "unfinished ownership remains explicit"
                                        })
                                    (fun () ->
                                        task {
                                            release.Set()

                                            let! exited =
                                                Galatea.TestSupport.TestWait.ForSignal(
                                                    ended.WaitHandle,
                                                    TimeSpan.FromSeconds 5.
                                                )

                                            Expect.isTrue exited "controlled closer exits"
                                        })
                        })
                testCaseTask "failed or prematurely stopped startup never accepts clients" (fun () ->
                    task {
                        for start in
                            [ (fun (_: CancellationToken) ->
                                  Task.FromException<unit>(InvalidOperationException "recovery failed"))
                              (fun _ -> raise (InvalidOperationException "synchronous recovery failed"))
                              (fun _ -> Task.FromResult()) ] do
                            let mutable accepting = false

                            let! result =
                                (runLifecycle
                                    start
                                    (fun _ ->
                                        accepting <- true
                                        Task.FromResult())
                                    (fun _ -> Task.FromResult())
                                    ignore
                                    CancellationToken.None)
                                    .WaitAsync(TimeSpan.FromSeconds 2.)

                            Expect.isError result "startup failure is reported"
                            Expect.isFalse accepting "transport cannot announce readiness after failed recovery"
                    })
                testCaseTask "scheduler failure stops and joins its transport before final cleanup" (fun () ->
                    task {
                        let scheduler = tcs ()
                        let cancelled = tcs ()
                        let release = tcs ()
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
                                (fun _ -> Task.FromResult())
                                (fun () ->
                                    cleanups <- cleanups + 1

                                    if cleanups = 2 then
                                        cleanedAfterJoin <- joined)
                                CancellationToken.None

                        do! cancelled.Task.WaitAsync(TimeSpan.FromSeconds 2.)
                        Expect.isFalse host.IsCompleted "stopping waits for transport cleanup"
                        release.SetResult()
                        let! result = host.WaitAsync(TimeSpan.FromSeconds 2.)

                        Expect.equal
                            result
                            (Error "scheduler failed")
                            "the scheduler failure remains the primary error"

                        Expect.equal cleanups 2 "history cleanup runs before startup and after joined shutdown"
                        Expect.isTrue cleanedAfterJoin "transport cleanup completed before host cleanup"
                    })
                testCaseTask "transport startup failure still joins the started scheduler" (fun () ->
                    task {
                        let mutable joined = false

                        let! result =
                            (runLifecycle
                                (fun token ->
                                    task {
                                        try
                                            do! Task.Delay(Timeout.Infinite, token)
                                        with :? OperationCanceledException ->
                                            ()

                                        joined <- true
                                    })
                                (fun _ -> raise (InvalidOperationException "transport startup failed"))
                                (fun _ -> Task.FromResult())
                                ignore
                                CancellationToken.None)
                                .WaitAsync(TimeSpan.FromSeconds 2.)

                        Expect.equal
                            result
                            (Error "transport startup failed")
                            "synchronous transport failure is preserved"

                        Expect.isTrue joined "scheduler drainage finishes before the host returns"
                    })
                testCaseTask
                    "stdio EOF waits for busy work and cancellation failures cannot skip scheduler join"
                    (fun () ->
                        task {
                            for throwingCancellation, cancelledDrain in [ false, false; true, false; false, true ] do
                                let idle = tcs ()
                                let mutable joined = false

                                let host =
                                    runLifecycle
                                        (fun token ->
                                            task {
                                                use _callback =
                                                    token.Register(fun () ->
                                                        if throwingCancellation then
                                                            raise (
                                                                InvalidOperationException "cancel callback failed"
                                                            ))

                                                try
                                                    do! Task.Delay(Timeout.Infinite, token)
                                                with :? OperationCanceledException ->
                                                    ()

                                                joined <- true

                                                if cancelledDrain then
                                                    raise (
                                                        OperationCanceledException("Drain cancellation failed", token)
                                                    )
                                            })
                                        (fun _ -> Task.FromResult())
                                        (fun ct -> idle.Task.WaitAsync ct)
                                        ignore
                                        CancellationToken.None

                                Expect.isFalse host.IsCompleted "EOF does not discard immediately executable work"
                                idle.SetResult()
                                let! result = host.WaitAsync(TimeSpan.FromSeconds 2.)

                                if throwingCancellation || cancelledDrain then
                                    Expect.isError result "cancellation callback or Drain failure remains visible"
                                else
                                    Expect.equal result (Ok()) "EOF ends once immediate work finishes"

                                Expect.isTrue joined "Run drainage is joined even after cancellation throws"
                        })
                testCaseTask "external host stop succeeds without hiding scheduler failures" (fun () ->
                    task {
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
                                            | Some "fault" ->
                                                raise (InvalidOperationException "scheduler stop failed")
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
                                    (fun _ -> Task.FromResult())
                                    ignore
                                    stop.Token

                            stop.Cancel()
                            let! result = host.WaitAsync(TimeSpan.FromSeconds 2.)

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
                    })
                testCaseTask "a failed client outcome is the host result without waiting for idle work" (fun () ->
                    task {
                        let mutable waitedForIdle = false

                        let! result =
                            (AgentHost.runLifecycle
                                (fun token -> task { do! Task.Delay(Timeout.Infinite, token) })
                                (fun _ _ -> Task.FromResult(Error "Backend disconnected before acknowledging input."))
                                (fun _ ->
                                    waitedForIdle <- true
                                    Task.FromResult())
                                ignore
                                CancellationToken.None)
                                .WaitAsync(TimeSpan.FromSeconds 2.)

                        Expect.equal
                            result
                            (Error "Backend disconnected before acknowledging input.")
                            "the client outcome reaches the host exit"

                        Expect.isFalse waitedForIdle "a failed client does not drain unrelated work"
                    })
                testCaseTask "a pre-cancelled host never starts accepting clients" (fun () ->
                    task {
                        use stop = new CancellationTokenSource()
                        stop.Cancel()
                        let mutable accepting = false

                        let! result =
                            (runLifecycle
                                (fun _ -> Task.FromResult())
                                (fun _ ->
                                    accepting <- true
                                    Task.FromResult())
                                (fun _ -> Task.FromResult())
                                ignore
                                stop.Token)
                                .WaitAsync(TimeSpan.FromSeconds 2.)

                        Expect.equal result (Ok()) "already requested shutdown is not an unexpected scheduler exit"
                        Expect.isFalse accepting "pre-cancellation cannot report readiness"
                    }) ] ]
