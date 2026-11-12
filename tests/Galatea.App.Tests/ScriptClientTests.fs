module Galatea.App.ScriptClientTests

open System
open System.Text.Json
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Protocol

let private input (text: string) =
    new MemoryStream(Encoding.UTF8.GetBytes text)

let private wait (work: Task<'a>) =
    task { return! work.WaitAsync(TimeSpan.FromSeconds 3.) }

let private waitUnit (work: Task) =
    task { return! work.WaitAsync(TimeSpan.FromSeconds 3.) }

let tests =
    testList
        "script client/integration"
        [ testCaseTask "relay creates one plain input Session and preserves structured message payloads"
          <| fun () ->
              task {
                  use peer = new ClientConnectionFixture()

                  use source =
                      input
                          "hello\nagain\n{\"kind\":\"message\",\"id\":\"explicit\",\"session\":\"other\",\"text\":\"world\",\"workdir\":\"/explicit\"}\n{\"kind\":\"message\",\"id\":\"existing\",\"session_id\":\"saved-session\",\"text\":\"continue\"}\n{\"kind\":\"message\",\"id\":\"selector\",\"session\":\"saved-selector\",\"text\":\"continue\"}\n"

                  use output = new StringWriter()
                  use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                  let running =
                      ScriptClient.relay "/selected" peer.Connection source output stop.Token

                  let plainRequests = ResizeArray<Request>()

                  for _ in 1..2 do
                      let! request = peer.ReadRequest stop.Token |> wait
                      do! peer.Notify(Notification.Accepted(Request.id request, "s", "i", 1L), stop.Token)
                      plainRequests.Add request

                  let structuredRequests = ResizeArray<Request>()

                  for _ in 1..3 do
                      let! request = peer.ReadRequest stop.Token |> wait
                      structuredRequests.Add request

                  let requests = List.ofSeq plainRequests @ List.ofSeq structuredRequests

                  match requests with
                  | [ Request.Message first
                      Request.Message second
                      Request.Message explicit
                      Request.Message existing
                      Request.Message selector ] ->
                      Expect.equal
                          (Message.workdir first)
                          (Some "/selected")
                          "first plain input creates the Session in the selected directory"

                      Expect.equal
                          (Message.workdir second)
                          None
                          "later plain input does not rebind the existing Session"

                      Expect.equal
                          (Message.selector first)
                          (Message.selector second)
                          "plain lines share one Session selector"

                      Expect.equal
                          (Message.workdir explicit)
                          (Some "/explicit")
                          "structured creation keeps its directory"

                      Expect.equal
                          (Message.workdir existing)
                          None
                          "existing Session ID does not acquire a creation-only directory"

                      Expect.equal (Message.sessionId existing) (Some "saved-session") "existing target is preserved"

                      Expect.equal
                          (Message.workdir selector)
                          None
                          "structured selector content is preserved for redelivery"
                  | requests -> failtestf "Expected messages, got %A" requests

                  Expect.isFalse running.IsCompleted "EOF waits for admissions"

                  for request in structuredRequests do
                      let! awaited5 = peer.Notify(Notification.Accepted(Request.id request, "s", "i", 1L), stop.Token)
                      let awaited5 = awaited5
                      awaited5

                  do! running |> waitUnit

                  Expect.equal
                      (output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Length)
                      5
                      "all receipts reach stdout"
              }
          testCaseTask "plain input keeps its creation directory after a refused first message"
          <| fun () ->
              task {
                  use peer = new ClientConnectionFixture()
                  use source = input "first\nsecond\n"
                  use output = new StringWriter()
                  use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                  let running =
                      ScriptClient.relay "/selected" peer.Connection source output stop.Token

                  let! first = peer.ReadRequest stop.Token |> wait

                  do!
                      peer.Notify(
                          Notification.Problem
                              { id = Some(Request.id first)
                                session = None
                                text = "capacity full" },
                          stop.Token
                      )

                  let! second = peer.ReadRequest stop.Token |> wait

                  match first, second with
                  | Request.Message first, Request.Message second ->
                      Expect.equal (Message.workdir first) (Some "/selected") "initial creation has a directory"

                      Expect.equal
                          (Message.workdir second)
                          (Message.workdir first)
                          "refusal does not establish an existing Session"

                      Expect.equal
                          (Message.selector second)
                          (Message.selector first)
                          "the same intended Session is retained"
                  | requests -> failtestf "Expected messages, got %A" requests

                  do! peer.Notify(Notification.Accepted(Request.id second, "s", "i", 1L), stop.Token)
                  do! running |> waitUnit
              }
          testCaseTask "mismatched response types and identities leave a query unconfirmed"
          <| fun () ->
              task {
                  for notification in
                      [ Notification.Accepted("query", "s", "i", 1L)
                        QueryResponseFixtures.notification (
                            "sessions",
                            "other",
                            SessionsQuery.toJson "unused" SessionsQuery.empty
                            |> JsonSerializer.SerializeToElement
                        ) ] do
                      use peer = new ClientConnectionFixture()
                      use source = input "{\"kind\":\"sessions\",\"id\":\"query\"}\n"
                      use output = new StringWriter()
                      use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                      let running =
                          ScriptClient.relay "/selected" peer.Connection source output stop.Token

                      let! awaited12 = peer.ReadRequest stop.Token |> wait
                      awaited12 |> ignore
                      do! peer.Notify(notification, stop.Token)
                      peer.Disconnect()

                      let! failure =
                          task {
                              try
                                  do! running |> waitUnit
                                  return None
                              with error ->
                                  return Some error.Message
                          }

                      Expect.isSome failure "only the matching query response can complete admission before disconnect"
              }
          testCaseTask "relay cancels a blocked send when writing or flushing output fails"
          <| fun () ->
              task {
                  for failOnFlush in [ false; true ] do
                      use peer = new ClientConnectionFixture()
                      use source = input "work\n"
                      use stop = new CancellationTokenSource()
                      let failure = IOException "Script output closed."

                      let cancelled =
                          TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)

                      use output =
                          { new StringWriter() with
                              override _.WriteLineAsync(_: ReadOnlyMemory<char>, _: CancellationToken) =
                                  if failOnFlush then
                                      Task.CompletedTask
                                  else
                                      Task.FromException failure

                              override _.FlushAsync(_: CancellationToken) = Task.FromException failure }

                      let connection =
                          { new IClientConnection with
                              member _.Read token = peer.Connection.Read token

                              member _.Send(request, token) =
                                  task {
                                      let! sent = peer.Connection.Send(request, token)

                                      try
                                          do! Task.Delay(Timeout.Infinite, token)
                                          return sent
                                      finally
                                          cancelled.TrySetResult token.IsCancellationRequested |> ignore
                                  }

                              member _.Reconnect token = peer.Connection.Reconnect token
                              member _.Close() = peer.Connection.Close() }

                      try
                          let running = ScriptClient.relay "/selected" connection source output stop.Token
                          let! awaited16 = peer.ReadRequest stop.Token |> wait
                          awaited16 |> ignore

                          do!
                              peer.Notify(
                                  Notification.Problem
                                      { id = None
                                        session = None
                                        text = "status" },
                                  stop.Token
                              )


                          let! reported =
                              task {
                                  try
                                      do! running |> waitUnit
                                      return None
                                  with error ->
                                      return Some error.Message
                              }

                          Expect.equal reported (Some failure.Message) "output failure remains the reported cause"
                          let! awaited20 = cancelled.Task |> wait
                          Expect.isTrue (awaited20) "the blocked send is cancelled before relay exits"
                          Expect.equal peer.PendingRequests 0 "output failure does not resend the request"
                      finally
                          stop.Cancel()
              }
          testCaseTask "standalone output failure cancels work draining after EOF"
          <| fun () ->
              task {
                  use peer = new ClientConnectionFixture()
                  use source = input ""
                  use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                  let entered =
                      TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                  let cancelled =
                      TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)

                  use output =
                      { new StringWriter() with
                          override _.WriteLineAsync(_: ReadOnlyMemory<char>, _: CancellationToken) =
                              Task.FromException(IOException "Output closed during drain.") }

                  let finish (token: CancellationToken) =
                      task {
                          entered.TrySetResult() |> ignore

                          try
                              do! Task.Delay(Timeout.Infinite, token)
                              return Ok()
                          finally
                              cancelled.TrySetResult token.IsCancellationRequested |> ignore
                      }

                  let running =
                      ScriptClient.relayAndDrain finish "/selected" peer.Connection source output stop.Token

                  do! entered.Task |> waitUnit

                  do!
                      peer.Notify(
                          Notification.Problem
                              { id = None
                                session = None
                                text = "late event" },
                          stop.Token
                      )


                  let! failure =
                      task {
                          try
                              do! running |> waitUnit
                              return None
                          with error ->
                              return Some error.Message
                      }

                  Expect.equal failure (Some "Output closed during drain.") "output failure reaches the owner"
                  let! awaited25 = cancelled.Task |> wait
                  Expect.isTrue (awaited25) "draining stops before the client returns"
              }
          testCaseTask "relay reports unknown admission after disconnect without resending"
          <| fun () ->
              task {
                  use peer = new ClientConnectionFixture()
                  use source = input "work\n"
                  use output = new StringWriter()
                  use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                  let running =
                      ScriptClient.relay "/selected" peer.Connection source output stop.Token

                  let! awaited26 = peer.ReadRequest stop.Token |> wait
                  awaited26 |> ignore
                  peer.Disconnect()

                  let! failure =
                      task {
                          try
                              do! running |> waitUnit
                              return None
                          with error ->
                              return Some error.Message
                      }

                  Expect.isSome failure "EOF cannot confirm a missing admission"
                  Expect.equal peer.PendingRequests 0 "the client never resent the action"
              } ]
