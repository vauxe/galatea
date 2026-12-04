module Galatea.App.InProcessTransportTests

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Protocol
open Galatea.App.Transport

let private wait (work: Task<'a>) =
    task { return! work.WaitAsync(TimeSpan.FromSeconds 5.) }

let private handlers snapshots failed =
    {
        request =
            fun request _ ->
                Task.FromResult(
                    ServerFrame.Reply(
                        HostReply.Accepted(AdmissionKind.Message, Request.id request, "session", "input", 1L)
                    )
                )
        failed = failed
        sessionDetail = fun _ -> None
        snapshots = fun () -> snapshots
        stop = ignore
    }

/// The problem code the host fault policy gives one handler outcome.
let private codeOf (handle: Request -> CancellationToken -> Task<Result<ServerFrame, string>>) =
    task {
        match! ClientHandlers.respond handle (Request.QuitAgent "q") CancellationToken.None with
        | ServerFrame.Problem problem -> return Some problem.code
        | _ -> return None
    }

let tests =
    testList
        "in-process transport/unit"
        [
            testCaseTask "a refusal and an unexpected fault carry stable problem codes"
            <| fun () ->
                task {
                    let! refused = codeOf (fun _ _ -> Task.FromResult(Error "no"))

                    let! faulted =
                        codeOf (fun _ _ ->
                            Task.FromException<Result<ServerFrame, string>>(InvalidOperationException "bug"))

                    Expect.equal refused (Some ProblemCode.Refused) "an expected refusal"
                    Expect.equal faulted (Some ProblemCode.Internal) "an unexpected fault"
                }
            testCaseTask "standalone delivers only the selected Session details and always delivers host markers"
            <| fun () ->
                task {
                    let first = ServerFrame.Event(HostEvent.Delta("first", None, false, "first"))
                    let second = ServerFrame.Event(HostEvent.Delta("second", None, false, "second"))
                    let marker = ServerFrame.Event(HostEvent.StartupNotice("instance", 0, "marker"))

                    let current =
                        { handlers [] raise with
                            request =
                                fun request _ ->
                                    match request with
                                    | Request.Subscribe(id, target) ->
                                        Task.FromResult(ServerFrame.Reply(HostReply.Subscribed(id, target)))
                                    | _ -> failtestf "Unexpected request %O" request
                        }

                    let connection =
                        TaskCompletionSource<IClientConnection>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let finished =
                        TaskCompletionSource<Result<unit, string>>(TaskCreationOptions.RunContinuationsAsynchronously)

                    use transport =
                        InProcessTransport.create (fun client _ _ ->
                            connection.SetResult client
                            finished.Task)

                    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let running = transport.Run(current, timeout.Token)

                    try
                        let! client = connection.Task |> wait

                        let expect notification =
                            task {
                                let! next = client.Read timeout.Token
                                Expect.equal next (Some(Ok notification)) "next routed notification"
                            }

                        transport.Publish first
                        transport.Publish marker
                        do! expect marker

                        let! result =
                            client.Send(Request.Subscribe("subscribe", Some "first"), timeout.Token)

                        Expect.isOk result "subscription sent"
                        transport.Publish second
                        transport.Publish first
                        transport.Publish marker
                        do! expect (ServerFrame.Reply(HostReply.Subscribed("subscribe", Some "first")))
                        do! expect first
                        do! expect marker

                        let! result = client.Send(Request.Subscribe("unsubscribe", None), timeout.Token)
                        Expect.isOk result "unsubscribe sent"
                        transport.Publish first
                        transport.Publish marker
                        do! expect (ServerFrame.Reply(HostReply.Subscribed("unsubscribe", None)))
                        do! expect marker
                    finally
                        finished.SetResult(Ok())

                    let! result = running |> wait
                    Expect.isOk result "client finished"
                }

            testCaseTask "standalone reconnect is an expected refusal"
            <| fun () ->
                task {
                    use transport =
                        InProcessTransport.create (fun connection _ cancellation ->
                            task {
                                let! outcome = connection.Reconnect cancellation

                                Expect.equal
                                    (outcome |> Result.map ignore)
                                    (Error "A standalone host has no separate connection to reopen.")
                                    "unsupported reconnect returns its reason without throwing"

                                return Ok()
                            })

                    let! outcome = transport.Run(handlers [] raise, CancellationToken.None) |> wait
                    Expect.equal outcome (Ok()) "refusal is handled by the client"
                }
            testCaseTask "quit agent bypasses a pending standalone request"
            <| fun () ->
                task {
                    let entered =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let released =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let current =
                        { handlers [] raise with
                            request =
                                fun request cancellation ->
                                    task {
                                        match request with
                                        | Request.QuitAgent id ->
                                            released.TrySetResult() |> ignore
                                            return ServerFrame.Reply(HostReply.Quitting id)
                                        | _ ->
                                            entered.TrySetResult() |> ignore
                                            do! released.Task.WaitAsync(TimeSpan.FromSeconds 3., cancellation)

                                            return
                                                ServerFrame.Reply(
                                                    HostReply.Accepted(
                                                        AdmissionKind.Message,
                                                        Request.id request,
                                                        "session",
                                                        "entry",
                                                        1L
                                                    )
                                                )
                                    }
                        }

                    use transport =
                        InProcessTransport.create (fun connection _ token ->
                            task {
                                let held = connection.Send(Request.Sessions("held", SessionsQuery.empty), token)

                                do! entered.Task.WaitAsync(TimeSpan.FromSeconds 3.)
                                Expect.isFalse held.IsCompleted "first request is held"
                                let! quit = connection.Send(Request.QuitAgent "quit", token)
                                Expect.equal quit (Ok()) "quit can enter while admission is pending"
                                let! sent = held
                                Expect.equal sent (Ok()) "held request leaves after shutdown request"

                                return Ok()
                            })

                    let! outcome = transport.Run(current, CancellationToken.None) |> wait
                    Expect.equal outcome (Ok()) "the client run succeeds"
                }
            testCaseTask "unexpected request faults reach the host with their original exception"
            <| fun () ->
                task {
                    for failure in
                        ([
                            InvalidOperationException "broken handler"
                            NullReferenceException "broken handler"
                            ArgumentException "broken handler"
                            System.Text.Json.JsonException "broken handler"
                            IO.IOException "broken handler"
                        ]
                        : exn list) do
                        let mutable reported: exn option = None

                        let current =
                            { handlers [] (fun error -> reported <- Some error) with
                                request = fun _ _ -> raise failure
                            }

                        use transport =
                            InProcessTransport.create (fun connection _ token ->
                                task {
                                    let! observed =
                                        task {
                                            try
                                                let! _ =
                                                    connection.Send(
                                                        Request.Sessions("fault", SessionsQuery.empty),
                                                        token
                                                    )

                                                return None
                                            with error ->
                                                return Some error
                                        }

                                    Expect.isTrue
                                        (observed |> Option.exists (fun error -> obj.ReferenceEquals(error, failure)))
                                        "request keeps the original exception"

                                    Expect.isTrue
                                        (reported |> Option.exists (fun error -> obj.ReferenceEquals(error, failure)))
                                        "host observes unexpected handler failure"

                                    return Ok()
                                })

                        let! outcome = transport.Run(current, CancellationToken.None) |> wait
                        Expect.equal outcome (Ok()) "the client run succeeds"
                }

            testCaseTask "a full standalone observation queue reports failure instead of dropping observations"
            <| fun () ->
                task {
                    let mutable reported: exn option = None

                    let notice =
                        ServerFrame.Problem
                            {
                                owner = ProblemOwner.Host
                                code = ProblemCode.Refused
                                text = "unread"
                            }

                    let current =
                        handlers (List.replicate (InProcessTransport.maximumQueued + 1) notice) (fun error ->
                            reported <- Some error)

                    use transport =
                        InProcessTransport.create (fun connection _ token ->
                            task {
                                let mutable receivedFailure = false

                                while not receivedFailure do
                                    let! item = connection.Read token

                                    match item with
                                    | Some(Error _) -> receivedFailure <- true
                                    | Some(Ok _) -> ()
                                    | None -> failtest "overflow must not look like a clean completion"

                                Expect.isSome reported "owner receives fatal overflow before accepting more work"

                                return Ok()
                            })

                    let! outcome = transport.Run(current, CancellationToken.None) |> wait
                    Expect.equal outcome (Ok()) "the client run succeeds"
                }
        ]
