module Galatea.App.ClientEffectsTests

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Protocol
open Galatea.Tui

let private request id =
    Request.Sessions(id, SessionsQuery.empty)

let private await (work: Task<'a>) =
    task { return! work.WaitAsync(TimeSpan.FromSeconds 5.) }

let private awaitTask (work: Task) =
    task { return! work.WaitAsync(TimeSpan.FromSeconds 5.) }

let tests =
    testList
        "client effects/unit"
        [
            testCase "synchronous effect results wait for the triggering event's remaining effects"
            <| fun () ->
                let observed = ResizeArray<string>()
                let mutable emit: ClientEvent -> unit = ignore
                let mutable committed = ""

                let handle =
                    function
                    | ClientEvent.Act(ClientAction.Progress name) ->
                        committed <- name
                        observed.Add("commit " + name)

                        if name = "first" then
                            emit (ClientEvent.Act(ClientAction.Progress "failure"))
                            Expect.equal committed "first" "a synchronous failure cannot reenter the current event"
                            observed.Add "second effect"

                        true
                    | _ -> failtest "unexpected event"

                emit <- ClientRuntime.eventHandler (fun () -> true) handle (fun () -> observed.Add "frame")

                emit (ClientEvent.Act(ClientAction.Progress "first"))

                Expect.sequenceEqual
                    observed
                    [ "commit first"; "second effect"; "commit failure"; "frame" ]
                    "effects precede their results"

            testCase "publication may enqueue another event without dropping it or reentering the handler"
            <| fun () ->
                let observed = ResizeArray<string>()
                let mutable emit: ClientEvent -> unit = ignore

                let handle =
                    function
                    | ClientEvent.Act(ClientAction.Progress name) ->
                        observed.Add name
                        true
                    | _ -> failtest "unexpected event"

                let publish () =
                    if observed.Count = 1 then
                        emit (ClientEvent.Act(ClientAction.Progress "published"))
                        Expect.equal observed.Count 1 "publication finishes before its callback commits"

                emit <- ClientRuntime.eventHandler (fun () -> true) handle publish

                emit (ClientEvent.Act(ClientAction.Progress "first"))
                Expect.sequenceEqual observed [ "first"; "published" ] "both events commit"

            testCase "stopping the host rejects queued and later effect results"
            <| fun () ->
                let mutable running = true
                let observed = ResizeArray<string>()
                let mutable emit: ClientEvent -> unit = ignore

                let handle =
                    function
                    | ClientEvent.Act(ClientAction.Progress name) ->
                        observed.Add name
                        emit (ClientEvent.Act(ClientAction.Progress "queued"))
                        running <- false
                        true
                    | _ -> failtest "unexpected event"

                emit <- ClientRuntime.eventHandler (fun () -> running) handle ignore

                emit (ClientEvent.Act(ClientAction.Progress "stop"))
                emit (ClientEvent.Act(ClientAction.Progress "late"))
                Expect.sequenceEqual observed [ "stop" ] "shutdown prevents further commits"

            testCaseTask "ordered sender stays off the dispatcher and rejects a full queue"
            <| fun () ->
                task {
                    let entered =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let release =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let completed =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let writes = ConcurrentQueue<string>()
                    let outcomes = ConcurrentQueue<string * SendOutcome>()
                    let connection = obj ()

                    use sender =
                        new OrderedConnectionSender<obj>(
                            connection,
                            (fun _ request cancellation ->
                                task {
                                    let id = Request.id request
                                    writes.Enqueue id

                                    if id = "first" then
                                        entered.TrySetResult() |> ignore
                                        do! release.Task.WaitAsync cancellation

                                    return Ok()
                                }),
                            (fun actual request outcome ->
                                Expect.isTrue
                                    (obj.ReferenceEquals(actual, connection))
                                    "completion retains connection identity"

                                outcomes.Enqueue((Request.id request, outcome))

                                if Request.id request = "second" then
                                    completed.TrySetResult() |> ignore

                                Task.FromResult()),
                            1,
                            TimeSpan.FromSeconds 3.,
                            CancellationToken.None
                        )

                    Expect.isTrue (sender.TrySend(request "first")) "first request accepted"
                    do! await entered.Task
                    let started = Stopwatch.StartNew()
                    Expect.isTrue (sender.TrySend(request "second")) "one waiting request accepted"
                    Expect.isFalse (sender.TrySend(request "third")) "full queue rejects without waiting"
                    Expect.isLessThan started.ElapsedMilliseconds 250L "enqueue does not await blocked send"
                    release.TrySetResult() |> ignore
                    do! await completed.Task

                    Expect.equal
                        (writes.ToArray() |> Array.toList)
                        [ "first"; "second" ]
                        "write order follows admission"

                    Expect.equal
                        (outcomes.ToArray() |> Array.map fst |> Array.toList)
                        [ "first"; "second" ]
                        "completion order follows write order"
                }

            testCaseTask "finish rejects new requests and drains accepted writes in order"
            <| fun () ->
                task {
                    let entered =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let release =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let writes = ConcurrentQueue<string>()
                    let outcomes = ConcurrentQueue<string * SendOutcome>()

                    use sender =
                        new OrderedConnectionSender<obj>(
                            obj (),
                            (fun _ request cancellation ->
                                task {
                                    let id = Request.id request
                                    writes.Enqueue id

                                    if id = "first" then
                                        entered.TrySetResult() |> ignore
                                        do! release.Task.WaitAsync cancellation

                                    return Ok()
                                }),
                            (fun _ request outcome ->
                                outcomes.Enqueue((Request.id request, outcome))
                                Task.FromResult()),
                            1,
                            TimeSpan.FromSeconds 3.,
                            CancellationToken.None
                        )

                    Expect.isTrue (sender.TrySend(request "first")) "first request accepted"
                    do! await entered.Task
                    Expect.isTrue (sender.TrySend(request "second")) "queued request accepted"
                    let finished = sender.Finish()
                    Expect.isFalse finished.IsCompleted "finish waits for blocked write"
                    Expect.isFalse (sender.TrySend(request "third")) "finish closes admission"
                    Expect.isTrue (obj.ReferenceEquals(finished, sender.Finish())) "finish is idempotent"
                    release.TrySetResult() |> ignore
                    do! awaitTask finished
                    Expect.equal (writes.ToArray() |> Array.toList) [ "first"; "second" ] "both requests were sent"

                    Expect.equal
                        (outcomes.ToArray() |> Array.toList)
                        [ "first", SendOutcome.Sent; "second", SendOutcome.Sent ]
                        "both completions are reported in order"
                }

            testCaseTask "close aborts a blocked write after finish"
            <| fun () ->
                task {
                    let entered =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let writes = ConcurrentQueue<string>()
                    let outcomes = ConcurrentQueue<SendOutcome>()

                    use sender =
                        new OrderedConnectionSender<obj>(
                            obj (),
                            (fun _ request cancellation ->
                                task {
                                    writes.Enqueue(Request.id request)
                                    entered.TrySetResult() |> ignore
                                    do! Task.Delay(Timeout.Infinite, cancellation)
                                    return Ok()
                                }),
                            (fun _ _ outcome ->
                                outcomes.Enqueue outcome
                                Task.FromResult()),
                            1,
                            TimeSpan.FromSeconds 3.,
                            CancellationToken.None
                        )

                    Expect.isTrue (sender.TrySend(request "first")) "blocked write accepted"
                    do! await entered.Task
                    Expect.isTrue (sender.TrySend(request "second")) "queued write accepted"
                    let finished = sender.Finish()
                    sender.Close()
                    sender.Close()
                    do! awaitTask finished
                    Expect.equal (writes.ToArray() |> Array.toList) [ "first" ] "queued write was aborted"
                    Expect.isEmpty (outcomes.ToArray()) "abort reports no stale completion"
                }

            testCaseTask "timeout cancels the actual send token and reports the captured connection"
            <| fun () ->
                task {
                    let entered =
                        TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let completed =
                        TaskCompletionSource<obj * string * SendOutcome>(
                            TaskCreationOptions.RunContinuationsAsynchronously
                        )

                    let connection = obj ()

                    use sender =
                        new OrderedConnectionSender<obj>(
                            connection,
                            (fun _ _ cancellation ->
                                task {
                                    entered.TrySetResult cancellation |> ignore
                                    do! Task.Delay(Timeout.Infinite, cancellation)
                                    return Ok()
                                }),
                            (fun actual request outcome ->
                                completed.TrySetResult((actual, Request.id request, outcome)) |> ignore
                                Task.FromResult()),
                            1,
                            TimeSpan.FromMilliseconds 50.,
                            CancellationToken.None
                        )

                    Expect.isTrue (sender.TrySend(request "timeout")) "request accepted"
                    let! actualToken = await entered.Task
                    let! actual, id, outcome = await completed.Task
                    Expect.isTrue actualToken.IsCancellationRequested "the token passed to Send is cancelled"
                    Expect.isTrue (obj.ReferenceEquals(actual, connection)) "failure carries its original connection"
                    Expect.equal id "timeout" "failure carries its request"
                    Expect.equal outcome SendOutcome.TimedOut "timeout is explicit"
                }
        ]
