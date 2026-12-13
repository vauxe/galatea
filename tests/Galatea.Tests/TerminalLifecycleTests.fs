module Galatea.Terminal.TerminalLifecycleTests

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.TestSupport
open Galatea.Terminal

let private waitUntil (description: string) (condition: unit -> bool) =
    task {
        let! ready = TestWait.Until(condition, TimeSpan.FromSeconds 5.)

        if not ready then
            failtestf "Timed out waiting for %s" description
    }

let private waitScreen (device: TestTerminalDevice) (text: string) =
    task {
        let! shown =
            TestWait.Until((fun () -> device.Contains text), TimeSpan.FromSeconds 5.)

        if not shown then
            failtestf "Timed out waiting for %O. Screen:\n%s" text device.Text
    }

type private FaultingDevice
    (
        inner: TestTerminalDevice,
        ?failStart: bool,
        ?failRead: bool,
        ?failRestoreWrite: bool,
        ?onRead: CancellationToken -> unit
    ) =
    let mutable stopped = false

    member _.Stopped = stopped

    interface ITerminalDevice with
        member _.Size = (inner :> ITerminalDevice).Size

        member _.Start() =
            if defaultArg failStart false then
                raise (IO.IOException "startup failed")

            (inner :> ITerminalDevice).Start()

        member _.Stop() =
            stopped <- true
            (inner :> ITerminalDevice).Stop()

        member _.Read(token) =
            onRead |> Option.iter (fun register -> register token)

            if defaultArg failRead false then
                Task.FromException<byte array>(IO.IOException "input failed")
            else
                (inner :> ITerminalDevice).Read token

        member _.Write(text, cancellation) =
            if defaultArg failRestoreWrite false && text.Contains "\u001b[?1049l" then
                raise (IO.IOException "output failed during restore")

            (inner :> ITerminalDevice).Write(text, cancellation)

        [<CLIEvent>]
        member _.Resized = (inner :> ITerminalDevice).Resized

type private LifecycleDevice(inner: TestTerminalDevice, onStart: unit -> unit, onStop: unit -> unit) =
    let mutable starts = 0
    let mutable stops = 0
    member _.Starts = Volatile.Read(&starts)
    member _.Stops = Volatile.Read(&stops)

    interface ITerminalDevice with
        member _.Size = (inner :> ITerminalDevice).Size

        member _.Start() =
            Interlocked.Increment(&starts) |> ignore
            onStart ()
            (inner :> ITerminalDevice).Start()

        member _.Stop() =
            Interlocked.Increment(&stops) |> ignore
            onStop ()
            (inner :> ITerminalDevice).Stop()

        member _.Read(token) = (inner :> ITerminalDevice).Read token

        member _.Write(text, token) =
            (inner :> ITerminalDevice).Write(text, token)

        [<CLIEvent>]
        member _.Resized = (inner :> ITerminalDevice).Resized

let private awaitRun (running: Task) =
    task { return! running.WaitAsync(TimeSpan.FromSeconds 5.) }

let private hold (entered: ManualResetEventSlim) (release: ManualResetEventSlim) () =
    entered.Set()
    Expect.isTrue (release.Wait(TimeSpan.FromSeconds 5.)) "lifecycle gate is released"

// These fixtures deliberately block synchronous device startup; they must not wait for a shared pool worker.
let private startBlocked (app: UiApp) token =
    Task.Factory
        .StartNew(
            Func<Task>(fun () -> app.RunAsync token),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        )
        .Unwrap()

let tests =
    testList
        "ui app.integration"
        [
            testCaseTask "lifecycle admits startup posts but rejects idle and stopped posts"
            <| fun () ->
                task {
                    let inner = TestTerminalDevice(24, 3)
                    use entered = new ManualResetEventSlim(false)
                    use release = new ManualResetEventSlim(false)
                    use executed = new ManualResetEventSlim(false)
                    let device = LifecycleDevice(inner, hold entered release, ignore)
                    let app = UiApp(device, (fun () -> UiFrame.Plain(Ui.text "READY")))
                    Expect.isFalse (app.TryPost ignore) "idle work is refused"
                    Expect.throwsT<InvalidOperationException> (fun () -> app.Post ignore) "Post reports refusal"
                    app.Stop()
                    app.Invalidate()
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                    let running = startBlocked app cancellation.Token

                    do!
                        (Galatea.TestSupport.withAsyncCleanup
                            (fun () ->
                                task {
                                    let! awaited4 =
                                        Galatea.TestSupport.TestWait.ForSignal(
                                            entered.WaitHandle,
                                            TimeSpan.FromSeconds 2.
                                        )

                                    Expect.isTrue (awaited4) "startup entered"
                                    Expect.isFalse app.Running "startup is not active presentation"
                                    Expect.isTrue (app.TryPost executed.Set) "startup work belongs to this run"
                                    release.Set()

                                    let! awaited5 =
                                        Galatea.TestSupport.TestWait.ForSignal(
                                            executed.WaitHandle,
                                            TimeSpan.FromSeconds 3.
                                        )

                                    Expect.isTrue (awaited5) "startup work executes"
                                    return! waitScreen inner "READY"
                                })
                            (fun () ->
                                task {
                                    app.Stop()
                                    release.Set()
                                    return! awaitRun running
                                }))

                    Expect.isFalse (app.TryPost ignore) "stopped work is refused"
                    Expect.equal device.Stops 1 "device restored once"
                }

            testCaseTask "lifecycle rejects duplicate startup and preserves stop during Start"
            <| fun () ->
                task {
                    let inner = TestTerminalDevice(24, 3)
                    use entered = new ManualResetEventSlim(false)
                    use release = new ManualResetEventSlim(false)
                    let device = LifecycleDevice(inner, hold entered release, ignore)
                    let app = UiApp(device, (fun () -> UiFrame.Plain(Ui.text "READY")))
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                    let running = startBlocked app cancellation.Token
                    let mutable executed = false

                    do!
                        (Galatea.TestSupport.withAsyncCleanup
                            (fun () ->
                                task {
                                    let! awaited7 =
                                        Galatea.TestSupport.TestWait.ForSignal(
                                            entered.WaitHandle,
                                            TimeSpan.FromSeconds 2.
                                        )

                                    Expect.isTrue (awaited7) "startup entered"

                                    do!
                                        (Galatea.TestSupport.throwsTask<InvalidOperationException>
                                            (fun () -> task { return! awaitRun (app.RunAsync CancellationToken.None) })
                                            "a second run cannot replace the first inbox")

                                    Expect.isTrue
                                        (app.TryPost(fun () -> executed <- true))
                                        "original inbox remains open"

                                    app.Stop()

                                    return Expect.isFalse (app.TryPost ignore) "Stop closes admission synchronously"
                                })
                            (fun () ->
                                task {
                                    app.Stop()
                                    release.Set()
                                    return! awaitRun running
                                }))

                    Expect.equal device.Starts 1 "duplicate did not touch the device"
                    Expect.equal device.Stops 1 "partial startup was restored"
                    Expect.equal inner.Output "" "cancelled Start never enters terminal modes"
                    Expect.isFalse executed "stop abandons pending work"
                    Expect.isFalse app.Running "run finished"
                }

            testCaseTask "lifecycle keeps the render failure when stopping input also fails"
            <| fun () ->
                task {
                    let primary = IO.IOException "Render failed."
                    let secondary = InvalidOperationException "Input stop failed."
                    let inner = TestTerminalDevice(24, 3)

                    let device =
                        FaultingDevice(
                            inner,
                            onRead = (fun token -> token.Register(fun () -> raise secondary) |> ignore)
                        )

                    let app = UiApp(device, (fun () -> raise primary), environment = (fun _ -> None))

                    try
                        do! awaitRun (app.RunAsync CancellationToken.None)
                        failtest "The render error should reach the caller."
                    with :? IO.IOException as observed ->
                        Expect.isTrue (obj.ReferenceEquals(observed, primary)) "stop preserves the render error"
                        let cleanup = nonNull observed.Data["Terminal stop"] :?> AggregateException
                        Expect.equal cleanup.InnerException secondary "the stop failure remains available"

                    Expect.isTrue device.Stopped "device cleanup ran"
                    Expect.isFalse (inner.Read _.AlternateScreen) "the terminal was restored"
                }

            testCaseTask "lifecycle retains ownership through cleanup and isolates old parent cancellation"
            <| fun () ->
                task {
                    let inner = TestTerminalDevice(24, 3)
                    use entered = new ManualResetEventSlim(false)
                    use release = new ManualResetEventSlim(false)
                    let device = LifecycleDevice(inner, ignore, hold entered release)
                    let app = UiApp(device, (fun () -> UiFrame.Plain(Ui.text "READY")))
                    use firstCancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                    let first = app.RunAsync firstCancellation.Token

                    do!
                        (Galatea.TestSupport.withAsyncCleanup
                            (fun () ->
                                task {
                                    do! waitScreen inner "READY"

                                    do!
                                        (Galatea.TestSupport.throwsTask<InvalidOperationException>
                                            (fun () -> task { return! awaitRun (app.RunAsync CancellationToken.None) })
                                            "an active run retains ownership")

                                    app.Stop()

                                    // The blocked device.Stop holds the pool worker that resumes the run.
                                    // Observe cleanup from a dedicated thread, then release the gate.
                                    do!
                                        Task.Factory.StartNew(
                                            Action(fun () ->
                                                try
                                                    Expect.isTrue
                                                        (entered.Wait(TimeSpan.FromSeconds 2.))
                                                        "cleanup entered"

                                                    Expect.isFalse app.Running "stopping is not running"
                                                    Expect.isFalse (app.TryPost ignore) "cleanup refuses work"

                                                    Expect.throwsT<InvalidOperationException>
                                                        (fun () ->
                                                            (awaitRun (app.RunAsync CancellationToken.None))
                                                                .GetAwaiter()
                                                                .GetResult())
                                                        "cleanup retains ownership"
                                                finally
                                                    release.Set()),
                                            CancellationToken.None,
                                            TaskCreationOptions.LongRunning,
                                            TaskScheduler.Default
                                        )
                                })
                            (fun () ->
                                task {
                                    app.Stop()
                                    release.Set()
                                    return! awaitRun first
                                }))

                    use secondCancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                    use executed = new ManualResetEventSlim(false)
                    let second = app.RunAsync secondCancellation.Token

                    do!
                        (Galatea.TestSupport.withAsyncCleanup
                            (fun () ->
                                task {
                                    do! waitUntil "second run active" (fun () -> app.Running)
                                    firstCancellation.Cancel()

                                    Expect.isTrue (app.TryPost executed.Set) "old token cannot close the new inbox"

                                    let! awaited11 =
                                        Galatea.TestSupport.TestWait.ForSignal(
                                            executed.WaitHandle,
                                            TimeSpan.FromSeconds 2.
                                        )

                                    return Expect.isTrue (awaited11) "new run still dispatches"
                                })
                            (fun () ->
                                task {
                                    app.Stop()
                                    return! awaitRun second
                                }))

                    Expect.equal device.Starts 2 "only admitted runs start"
                    Expect.equal device.Stops 2 "each run restores the device"
                }

            testCaseTask "lifecycle releases ownership after startup failure"
            <| fun () ->
                task {
                    let inner = TestTerminalDevice(24, 3)
                    let mutable fail = true

                    let start () =
                        if fail then
                            raise (IO.IOException "startup failed")

                    let device = LifecycleDevice(inner, start, ignore)
                    let app = UiApp(device, (fun () -> UiFrame.Plain(Ui.text "READY")))

                    do!
                        (Galatea.TestSupport.throwsTask<IO.IOException>
                            (fun () -> task { return! awaitRun (app.RunAsync CancellationToken.None) })
                            "startup failure propagates")

                    Expect.isFalse (app.TryPost ignore) "failed run closes admission"
                    fail <- false
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                    let running = app.RunAsync cancellation.Token

                    do!
                        (Galatea.TestSupport.withAsyncCleanup
                            (fun () -> task { return! waitScreen inner "READY" })
                            (fun () ->
                                task {
                                    app.Stop()
                                    return! awaitRun running
                                }))

                    Expect.equal device.Starts 2 "retry acquires ownership"
                    Expect.equal device.Stops 2 "failed and successful runs both clean up"
                }

            testCaseTask "lifecycle handles parent cancellation before and during startup"
            <| fun () ->
                task {
                    let inner = TestTerminalDevice(24, 3)
                    use entered = new ManualResetEventSlim(false)
                    use release = new ManualResetEventSlim(false)
                    let device = LifecycleDevice(inner, hold entered release, ignore)
                    let app = UiApp(device, (fun () -> UiFrame.Plain(Ui.text "READY")))
                    use cancelled = new CancellationTokenSource()
                    cancelled.Cancel()

                    let! rejected =
                        task {
                            try
                                do! awaitRun (app.RunAsync cancelled.Token)
                                return false
                            with :? OperationCanceledException ->
                                return true
                        }

                    Expect.isTrue rejected "cancelled admission is reported"
                    Expect.equal device.Starts 0 "cancelled admission never starts"
                    Expect.equal device.Stops 0 "cancelled admission never stops an unused device"
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                    let running = startBlocked app cancellation.Token

                    do!
                        (Galatea.TestSupport.withAsyncCleanup
                            (fun () ->
                                task {
                                    let! awaited13 =
                                        Galatea.TestSupport.TestWait.ForSignal(
                                            entered.WaitHandle,
                                            TimeSpan.FromSeconds 2.
                                        )

                                    Expect.isTrue (awaited13) "startup entered"
                                    cancellation.Cancel()

                                    return Expect.isFalse (app.TryPost ignore) "parent cancellation closes admission"
                                })
                            (fun () ->
                                task {
                                    app.Stop()
                                    release.Set()
                                    return! awaitRun running
                                }))

                    Expect.equal inner.Output "" "cancelled startup writes no terminal escapes"
                    Expect.equal device.Stops 1 "cancelled startup restores the device"
                }

            testCaseTask "lifecycle joins pending cancellation callbacks when stopping during suspension"
            <| fun () ->
                task {
                    let inner = TestTerminalDevice(24, 3)
                    let device = LifecycleDevice(inner, ignore, ignore)
                    let app = UiApp(device, (fun () -> UiFrame.Plain(Ui.text "READY")))
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                    let running = app.RunAsync cancellation.Token
                    let mutable callbackRan = false
                    let mutable editorResultApplied = false
                    let mutable registration = Unchecked.defaultof<CancellationTokenRegistration>

                    do!
                        Galatea.TestSupport.withAsyncCleanup
                            (fun () ->
                                task {
                                    do! waitScreen inner "READY"

                                    app.Post(fun () ->
                                        app.Suspend(fun token ->
                                            registration <- token.Register(fun () -> callbackRan <- true)
                                            app.Stop()
                                            Task.FromResult(fun () -> editorResultApplied <- true))
                                        |> ignore)

                                    do! awaitRun running

                                    Expect.isTrue callbackRan "run completion waits for the cancellation callback"

                                    Expect.equal device.Stops 1 "suspension restores the terminal once"

                                    Expect.isFalse editorResultApplied "stopping discards a completed editor result"
                                })
                            (fun () ->
                                task {
                                    app.Stop()
                                    do! awaitRun running
                                    registration.Dispose()
                                })
                }

        ]
