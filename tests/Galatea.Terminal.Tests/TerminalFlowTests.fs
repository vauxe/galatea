module Galatea.Terminal.TerminalFlowTests

open System
open System.Diagnostics
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Terminal

let private finish (pending: Task) =
    task { return! pending.WaitAsync(TimeSpan.FromSeconds 2.) }

let private expectCancelled pending =
    task {
        try
            do! finish pending
            return failtest "Expected cancellation"
        with :? OperationCanceledException ->
            return ()
    }

let private take (mailbox: UiMailbox) =
    mailbox.TryTake()
    |> Option.defaultWith (fun () -> failtest "Expected admitted work")

let private frame text =
    let cells = CellBuffer(16, 2)
    cells.Write(0, 0, text, Style.Default) |> ignore
    { Cells = cells; Cursor = ValueNone }

let private completed (presentation: TerminalPresentation<string>) =
    task {
        let started = Stopwatch.GetTimestamp()
        let mutable result = presentation.Poll()

        while result.IsNone && Stopwatch.GetElapsedTime(started).TotalSeconds < 2. do
            do! System.Threading.Tasks.Task.Delay(1)
            result <- presentation.Poll()

        return
            result
            |> Option.defaultWith (fun () -> failtest "Frame completion did not arrive")
    }

let tests =
    testList
        "terminal flow"
        [ testList
              "unit"
              [ testCaseTask "input capacity includes dequeued work and control signals stay independent"
                <| fun () ->
                    task {
                        use mailbox = new UiMailbox(inputBatches = 1)
                        do! (mailbox.SendInputAsync([ TextInput "first" ], CancellationToken.None) |> finish)
                        use first = take mailbox
                        let waiting = mailbox.SendInputAsync([ TextInput "second" ], CancellationToken.None)
                        Expect.isFalse waiting.IsCompleted "dequeue does not release admission"

                        for _ in 1..1000 do
                            mailbox.Signal UiSignal.Resize
                            mailbox.Signal UiSignal.Invalidate
                            mailbox.Signal UiSignal.OutputReady

                        Expect.equal
                            (mailbox.TakeSignals())
                            (UiSignal.Resize ||| UiSignal.Invalidate ||| UiSignal.OutputReady)
                            "signals are coalesced outside work capacity"

                        Expect.equal (mailbox.TakeSignals()) UiSignal.None "signals are consumed once"
                        (first :> IDisposable).Dispose()
                        do! finish waiting
                        use second = take mailbox

                        match second.Message with
                        | Input [ TextInput text ] -> Expect.equal text "second" "input remains ordered"
                        | _ -> failtest "Unexpected input"
                    }

                testCaseTask "input byte budget gives a large paste exclusive admission"
                <| fun () ->
                    task {
                        use mailbox = new UiMailbox(inputBatches = 8, inputBytes = 256)

                        do!
                            (mailbox.SendInputAsync([ TextInput(String('a', 64)) ], CancellationToken.None)
                             |> finish)

                        use first = take mailbox

                        let second =
                            mailbox.SendInputAsync([ TextInput(String('b', 64)) ], CancellationToken.None)

                        Expect.isFalse second.IsCompleted "byte budget binds before batch count"
                        (first :> IDisposable).Dispose()
                        do! finish second
                        use next = take mailbox

                        let paste =
                            mailbox.SendInputAsync([ Paste(String('p', 1024)) ], CancellationToken.None)

                        Expect.isFalse paste.IsCompleted "large paste waits until all prior input is dispatched"
                        (next :> IDisposable).Dispose()
                        do! finish paste
                        use large = take mailbox

                        let following =
                            mailbox.SendInputAsync([ KeyInput(KeyPress.Of Key.Enter) ], CancellationToken.None)

                        Expect.isFalse following.IsCompleted "large paste excludes subsequent input"
                        (large :> IDisposable).Dispose()
                        do! finish following
                        use last = take mailbox

                        match last.Message with
                        | Input [ KeyInput press ] -> Expect.equal press.Key Key.Enter "a key after paste is retained"
                        | _ -> failtest "Unexpected trailing input"
                    }

                testCaseTask "posted work has separate capacity and preserves admission order"
                <| fun () ->
                    task {
                        use mailbox = new UiMailbox(inputBatches = 1, postedActions = 1)
                        do! (mailbox.SendInputAsync([ TextInput "first" ], CancellationToken.None) |> finish)
                        Expect.isTrue (mailbox.TryPost ignore) "input cannot occupy the reserved action slot"
                        use first = take mailbox
                        let next = mailbox.FinishInputAsync(CancellationToken.None)
                        (first :> IDisposable).Dispose()
                        do! finish next
                        use action = take mailbox
                        Expect.isFalse (mailbox.TryPost ignore) "dequeued action still reserves its slot"

                        match action.Message with
                        | Run _ -> ()
                        | _ -> failtest "Posted action must precede EOF"

                        (action :> IDisposable).Dispose()
                        (action :> IDisposable).Dispose()
                        Expect.isTrue (mailbox.TryPost ignore) "acknowledgment is idempotent"
                        use eof = take mailbox

                        match eof.Message with
                        | Finish -> ()
                        | _ -> failtest "EOF keeps its admitted position"
                    }

                testCaseTask "cancellation and close release blocked admission without inserting work"
                <| fun () ->
                    task {
                        let mailbox = new UiMailbox(inputBatches = 1)
                        use _firstOwner = mailbox
                        do! (mailbox.SendInputAsync([ TextInput "first" ], CancellationToken.None) |> finish)
                        use cancellation = new CancellationTokenSource()

                        let cancelled =
                            mailbox.SendInputAsync([ TextInput "cancelled" ], cancellation.Token)

                        cancellation.Cancel()
                        do! expectCancelled cancelled
                        let closed = mailbox.SendInputAsync([ TextInput "closed" ], CancellationToken.None)
                        (mailbox :> IDisposable).Dispose()

                        do!
                            (Galatea.TestSupport.throwsTask<ObjectDisposedException>
                                (fun () -> task { return! finish closed })
                                "close wakes blocked producers")

                        Expect.isFalse (mailbox.TryPost ignore) "closed mailbox rejects actions"
                        mailbox.Signal UiSignal.OutputReady
                        Expect.isNone (mailbox.TryTake()) "no cancelled work was inserted"
                    }

                testCaseTask "cancelled mailbox waits do not run cleanup inside the cancellation callback"
                <| fun () ->
                    task {
                        use mailbox = new UiMailbox()
                        use cancellation = new CancellationTokenSource()
                        use readerStopped = new ManualResetEventSlim(false)
                        use _readerRegistration = cancellation.Token.Register(fun () -> readerStopped.Set())
                        let pending = mailbox.WaitAsync cancellation.Token

                        let cleanup =
                            pending
                                .ContinueWith(
                                    (fun (_: Task) ->
                                        task {
                                            return!
                                                Galatea.TestSupport.TestWait.ForSignal(
                                                    readerStopped.WaitHandle,
                                                    TimeSpan.FromSeconds 1.
                                                )

                                        }),
                                    CancellationToken.None,
                                    TaskContinuationOptions.ExecuteSynchronously,
                                    TaskScheduler.Default
                                )
                                .Unwrap()

                        cancellation.Cancel()
                        do! finish cleanup
                        Expect.isTrue cleanup.Result "cleanup can join an earlier cancellation registration"
                    }

                testCaseTask "writer rejects a second operation even after its queue slot is consumed"
                <| fun () ->
                    task {
                        use entered = new ManualResetEventSlim(false)
                        use cancellation = new CancellationTokenSource()

                        use writer =
                            new TerminalWriter(fun (text, token) ->
                                if text = "blocked" then
                                    entered.Set()
                                    token.WaitHandle.WaitOne() |> ignore
                                    token.ThrowIfCancellationRequested())

                        try
                            let pending = writer.WriteAsync("blocked", cancellation.Token)

                            let! awaited3 =
                                Galatea.TestSupport.TestWait.ForSignal(entered.WaitHandle, TimeSpan.FromSeconds 2.)

                            Expect.isTrue (awaited3) "transport owns the first write"

                            Expect.throwsT<InvalidOperationException>
                                (fun () -> writer.WriteAsync("second", CancellationToken.None) |> ignore)
                                "active transport counts toward admission"

                            cancellation.Cancel()

                            do!
                                (Galatea.TestSupport.throwsTask<OperationCanceledException>
                                    (fun () -> task { return! finish pending })
                                    "cancelled write ends")

                            do! (writer.WriteAsync("recovery", CancellationToken.None) |> finish)
                        finally
                            cancellation.Cancel()
                    }

                testCaseTask "presentation commits a paired frame and preserves repaint during output"
                <| fun () ->
                    task {
                        use entered = new ManualResetEventSlim(false)
                        use release = new ManualResetEventSlim(false)

                        use writer =
                            new TerminalWriter(fun _ ->
                                entered.Set()
                                release.Wait())

                        let presentation = TerminalPresentation<string>()

                        let prepare label =
                            presentation.Prepare(
                                OutputOptions.Conservative,
                                frame "same",
                                label,
                                Stopwatch.GetTimestamp()
                            )

                        try
                            let first = prepare "first layout"

                            Expect.isNone
                                (presentation.SubmitFrame(writer, first, CancellationToken.None, ignore))
                                "frame is pending"

                            let! awaited4 =
                                Galatea.TestSupport.TestWait.ForSignal(entered.WaitHandle, TimeSpan.FromSeconds 2.)

                            Expect.isTrue (awaited4) "write starts"
                            Expect.isNone presentation.Displayed "unwritten layout is not visible"

                            Expect.throwsT<InvalidOperationException>
                                (fun () -> prepare "extra" |> ignore)
                                "busy presentation refuses another frame"

                            presentation.Reset()
                            release.Set()
                            let! awaited5 = completed presentation
                            awaited5 |> ignore
                            Expect.equal presentation.Displayed (Some "first layout") "matching layout commits"

                            Expect.throwsT<InvalidOperationException>
                                (fun () ->
                                    presentation.SubmitFrame(writer, first, CancellationToken.None, ignore)
                                    |> ignore)
                                "an old prepared delta cannot be resubmitted against a newer baseline"

                            let repaint = prepare "repaint layout"
                            Expect.isGreaterThan repaint.Text.Length 0 "old completion cannot cancel a repaint request"

                            presentation.SubmitFrame(writer, repaint, CancellationToken.None, ignore)
                            |> ignore

                            let! awaited6 = completed presentation
                            awaited6 |> ignore
                            let unchanged = prepare "new hit metadata"
                            Expect.equal unchanged.Text "" "diff uses the last successful frame"

                            Expect.isSome
                                (presentation.SubmitFrame(writer, unchanged, CancellationToken.None, ignore))
                                "empty output commits without transport"

                            Expect.equal
                                presentation.Displayed
                                (Some "new hit metadata")
                                "identical cells can update hit metadata"
                        finally
                            release.Set()
                            presentation.JoinPending()
                    }

                testCaseTask "failed presentation keeps its previous layout and diff baseline"
                <| fun () ->
                    task {
                        let mutable fail = false

                        use writer =
                            new TerminalWriter(fun _ ->
                                if fail then
                                    raise (IO.IOException "partial output"))

                        let presentation = TerminalPresentation<string>()

                        let prepare text =
                            presentation.Prepare(OutputOptions.Conservative, frame text, text, Stopwatch.GetTimestamp())

                        presentation.SubmitFrame(writer, prepare "first", CancellationToken.None, ignore)
                        |> ignore

                        let! awaited7 = completed presentation
                        awaited7 |> ignore
                        fail <- true

                        presentation.SubmitFrame(writer, prepare "failed", CancellationToken.None, ignore)
                        |> ignore

                        do!
                            (Galatea.TestSupport.throwsTask<IO.IOException>
                                (fun () ->
                                    task {
                                        let! _ = completed presentation
                                        return ()
                                    })
                                "transport failure propagates")

                        Expect.equal presentation.Displayed (Some "first") "failed metadata never commits"
                        Expect.equal (prepare "first").Text "" "failed frame never changes the diff baseline"
                    } ] ]
