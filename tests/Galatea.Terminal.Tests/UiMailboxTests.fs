module Galatea.Terminal.UiMailboxTests

open System
open System.Threading
open Expecto
open Galatea.TestSupport

let tests =
    testList
        "UI mailbox/unit"
        [
            testCaseTask "posted work waits for dispatch completion while input retains its own budget"
            <| fun () ->
                task {
                    use mailbox = new UiMailbox(inputBatches = 1, postedActions = 1)
                    let mutable value = 0
                    Expect.isTrue (mailbox.TryPost(fun () -> value <- 1)) "first action is admitted"
                    let later = mailbox.PostAsync((fun () -> value <- 2), CancellationToken.None)
                    Expect.isFalse later.IsCompleted "full action capacity applies backpressure"
                    do! mailbox.SendInputAsync([ TextInput "typed" ], CancellationToken.None)
                    use first = mailbox.TryTake().Value

                    match first.Message with
                    | UiMessage.Run action -> action ()
                    | _ -> failtest "first delivery is the admitted action"

                    Expect.isFalse later.IsCompleted "dequeue alone does not release reserved capacity"
                    (first :> IDisposable).Dispose()
                    let! accepted = later.WaitAsync(TimeSpan.FromSeconds 2.)
                    Expect.isTrue accepted "completed dispatch admits the producer"
                    use input = mailbox.TryTake().Value

                    match input.Message with
                    | UiMessage.Input [ TextInput "typed" ] -> ()
                    | _ -> failtest "input keeps its order ahead of the waiting action"

                    use second = mailbox.TryTake().Value

                    match second.Message with
                    | UiMessage.Run action -> action ()
                    | _ -> failtest "second action is delivered without dropping work"

                    Expect.equal value 2 "both actions execute in order"
                }
            testCaseTask "already cancelled clipboard request never signals the loop"
            <| fun () ->
                task {
                    use mailbox = new UiMailbox()
                    let! result = mailbox.WriteClipboardAsync("copy", CancellationToken(true))

                    Expect.equal result (Error "Terminal copy cancelled.") "pre-cancelled receipt"
                    Expect.equal (mailbox.TakeSignals()) UiSignal.None "no request was enqueued"
                    Expect.isNone (mailbox.TakeClipboard()) "nothing can reach the terminal"
                }
            testCaseTask "cancellation wakes a blocked producer without consuming another action slot"
            <| fun () ->
                task {
                    use mailbox = new UiMailbox(postedActions = 1)
                    Expect.isTrue (mailbox.TryPost ignore) "fill the action budget"
                    use cancel = new CancellationTokenSource()
                    let blocked = mailbox.PostAsync(ignore, cancel.Token)
                    cancel.Cancel()

                    do!
                        throwsTask<OperationCanceledException>
                            (fun () ->
                                task {
                                    let! _ = blocked
                                    return ()
                                })
                            "producer cancellation propagates"

                    use first = mailbox.TryTake().Value
                    (first :> IDisposable).Dispose()
                    let! accepted = mailbox.PostAsync(ignore, CancellationToken.None)
                    Expect.isTrue accepted "cancelled producers do not leak quota"
                }
            testCaseTask "closing wakes blocked producers and rejects later posts"
            <| fun () ->
                task {
                    use mailbox = new UiMailbox(postedActions = 1)
                    Expect.isTrue (mailbox.TryPost ignore) "fill the action budget"
                    let blocked = mailbox.PostAsync(ignore, CancellationToken.None)
                    (mailbox :> IDisposable).Dispose()
                    let! accepted = blocked.WaitAsync(TimeSpan.FromSeconds 2.)
                    Expect.isFalse accepted "close rejects waiting work"
                    let! later = mailbox.PostAsync(ignore, CancellationToken.None)
                    Expect.isFalse later "closed work cannot enter a later run"
                }
        ]
