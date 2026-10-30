module Galatea.App.InProcessTransportTests

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Protocol

let private wait (work: Task<'a>) =
    work.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()

let private handlers snapshots failed =
    { request = fun request _ -> Notification.Accepted(Request.id request, "session", "input", 1L)
      failed = failed
      snapshots = fun () -> snapshots
      waitForCompletion = fun _ _ -> Task.FromResult(Ok()) }

let tests =
    testList
        "in-process transport/unit"
        [ testCase "oversized input is refused before admission and the next request still works"
          <| fun () ->
              let mutable admitted = 0
              let baseHandlers = handlers [] raise

              let current =
                  { baseHandlers with
                      request =
                          fun request token ->
                              admitted <- admitted + 1
                              baseHandlers.request request token }

              use transport =
                  InProcessTransport.create (fun connection finish token ->
                      task {
                          let message text =
                              Request.Message
                                  { id = "direct"
                                    target = MessageTarget.Selector("main", Some "/workspace", None, None)
                                    text = text
                                    attachments = []
                                    captures = []
                                    context_only = false
                                    capture = None }

                          let! refused = connection.Send(message (String('x', ClientLimits.maxObjectUtf8Bytes)), token)
                          Expect.isError refused "large request does not bypass the normal interface bound"
                          Expect.equal admitted 0 "refusal precedes backend mutation"
                          let! sent = connection.Send(message "hello", token)
                          Expect.equal sent (Ok()) "connection remains usable"
                          let! receipt = connection.Read token

                          Expect.equal
                              receipt
                              (Some(Ok(Notification.Accepted("direct", "session", "input", 1L))))
                              "typed receipt"

                          let! outcome = finish token
                          Expect.equal outcome (Ok()) "explicit drain completion"
                          let! ended = connection.Read token
                          Expect.isNone ended "drained connection ends after its receipts"
                      })

              transport.Run(current, CancellationToken.None) |> wait
              Expect.equal admitted 1 "one valid admission"
          testCase "quit agent bypasses a pending standalone request"
          <| fun () ->
              use entered = new ManualResetEventSlim()
              use released = new ManualResetEventSlim()

              let current =
                  { handlers [] raise with
                      request =
                          fun request _ ->
                              match request with
                              | Request.QuitAgent id ->
                                  released.Set()
                                  Notification.Quitting id
                              | _ ->
                                  entered.Set()

                                  if not (released.Wait(TimeSpan.FromSeconds 3.)) then
                                      failtest "quit waited behind admission"

                                  Notification.Accepted(Request.id request, "session", "entry", 1L) }

              use transport =
                  InProcessTransport.create (fun connection _ token ->
                      task {
                          let held = connection.Send(Request.Sessions("held", SessionsQuery.empty), token)
                          Expect.isTrue (entered.Wait(TimeSpan.FromSeconds 3.)) "first request is held"
                          let! quit = connection.Send(Request.QuitAgent "quit", token)
                          Expect.equal quit (Ok()) "quit can enter while admission is pending"
                          let! sent = held
                          Expect.equal sent (Ok()) "held request leaves after shutdown request"
                      })

              transport.Run(current, CancellationToken.None) |> wait
          testCase "unexpected request faults reach the host with their original exception"
          <| fun () ->
              for failure in
                  ([ InvalidOperationException "broken handler"
                     NullReferenceException "broken handler"
                     ArgumentException "broken handler"
                     System.Text.Json.JsonException "broken handler"
                     IO.IOException "broken handler" ]
                  : exn list) do
                  let mutable reported: exn option = None

                  let current =
                      { handlers [] (fun error -> reported <- Some error) with
                          request = fun _ _ -> raise failure }

                  use transport =
                      InProcessTransport.create (fun connection _ token ->
                          task {
                              let! observed =
                                  task {
                                      try
                                          let! _ =
                                              connection.Send(Request.Sessions("fault", SessionsQuery.empty), token)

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
                          })

                  transport.Run(current, CancellationToken.None) |> wait

          testCase "a full standalone observation queue reports failure instead of dropping observations"
          <| fun () ->
              let mutable reported: exn option = None

              let notice =
                  Notification.Problem
                      { id = None
                        session = None
                        text = String('x', 600000) }

              let current =
                  handlers (List.replicate 16 notice) (fun error -> reported <- Some error)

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
                      })

              transport.Run(current, CancellationToken.None) |> wait ]
