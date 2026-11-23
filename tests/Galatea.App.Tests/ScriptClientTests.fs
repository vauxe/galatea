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

/// The relay failure: an unsuccessful outcome or an exception.
let private failureOf (running: Task<Result<unit, string>>) =
    task {
        try
            match! running |> wait with
            | Ok() -> return None
            | Error detail -> return Some detail
        with error ->
            return Some error.Message
    }

let tests =
    testList
        "script client/integration"
        [ testCaseTask "continuous notifications do not starve ready input and sends"
          <| fun () ->
              task {
                  let sent =
                      TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                  let mutable emitted = 0
                  use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                  use source = input "{\"kind\":\"sessions\",\"id\":\"query\"}\n"

                  use output =
                      { new StringWriter() with
                          override _.WriteLineAsync(_: ReadOnlyMemory<char>, _: CancellationToken) =
                              task {
                                  do! Task.Yield()
                                  emitted <- emitted + 1

                                  if emitted = 8 then
                                      raise (IOException "notification sentinel")
                              }
                              :> Task }

                  let connection =
                      { new IClientConnection with
                          member _.Read _ =
                              Task.FromResult(
                                  Some(
                                      Ok(
                                          Notification.Problem
                                              { id = None
                                                session = None
                                                code = ProblemCode.Refused
                                                text = "notice" }
                                      )
                                  )
                              )

                          member _.Send(_, _) =
                              sent.TrySetResult() |> ignore
                              Task.FromResult(Ok())

                          member _.Reconnect _ = Task.FromResult(Error "No reconnect.")
                          member _.Close() = Task.CompletedTask }

                  let! failure = ScriptClient.relay "/selected" connection source output stop.Token |> failureOf
                  Expect.equal failure (Some "notification sentinel") "bounded event stream reaches its sentinel"
                  Expect.isTrue sent.Task.IsCompletedSuccessfully "ready input sends before the event sentinel"
              }
          testCaseTask "next-line quit bypasses a blocked send or plain receipt and joins cancelled work"
          <| fun () ->
              task {
                  for blockSend in [ true; false ] do
                      use peer = new ClientConnectionFixture()
                      use source = input "first\n{\"kind\":\"quit_agent\",\"id\":\"quit\"}\nignored\n"
                      use output = new StringWriter()
                      use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                      let cancelled =
                          TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)

                      let connection =
                          { new IClientConnection with
                              member _.Read token = peer.Connection.Read token

                              member _.Send(request, token) =
                                  task {
                                      let! sent = peer.Connection.Send(request, token)

                                      match request with
                                      | Request.QuitAgent _
                                      | Request.Subscribe _ -> return sent
                                      | _ when blockSend ->
                                          try
                                              do! Task.Delay(Timeout.Infinite, token)
                                              return sent
                                          finally
                                              cancelled.TrySetResult token.IsCancellationRequested |> ignore
                                      | _ -> return sent
                                  }

                              member _.Reconnect token = peer.Connection.Reconnect token
                              member _.Close() = peer.Connection.Close() }

                      let running = ScriptClient.relay "/selected" connection source output stop.Token
                      let! ordinary = peer.ReadRequest stop.Token |> wait

                      Expect.isFalse
                          (match ordinary with
                           | Request.QuitAgent _ -> true
                           | _ -> false)
                          "ordinary input stays first"

                      let! quit = peer.ReadRequest stop.Token |> wait
                      Expect.equal quit (Request.QuitAgent "quit") "quit reaches the backend before ordinary completion"
                      do! peer.Notify(Notification.Quitting "quit", stop.Token)
                      let! outcome = running |> wait

                      Expect.equal
                          outcome
                          (Error "Agent shutdown was confirmed, but earlier input remains unacknowledged.")
                          "shutdown does not claim admission"

                      if blockSend then
                          Expect.isTrue cancelled.Task.IsCompletedSuccessfully "blocked send has stopped before return"
                          let! wasCancelled = cancelled.Task
                          Expect.isTrue wasCancelled "shutdown cancels the blocked send"

                      Expect.equal peer.PendingRequests 0 "input following quit is never sent"
              }
          testCaseTask "ordinary lookahead stops before a later quit and binds after the prior receipt"
          <| fun () ->
              task {
                  use peer = new ClientConnectionFixture()

                  let bytes =
                      Encoding.UTF8.GetBytes "first\nsecond\n{\"kind\":\"quit_agent\",\"id\":\"quit\"}\n"

                  let mutable reads = 0

                  use source =
                      { new MemoryStream(bytes) with
                          override this.ReadAsync(buffer: Memory<byte>, cancellation: CancellationToken) =
                              reads <- reads + 1
                              let start = int this.Position
                              let newline = Array.IndexOf(bytes, 10uy, start)

                              let length =
                                  if newline < 0 then
                                      bytes.Length - start
                                  else
                                      newline - start + 1

                              base.ReadAsync(buffer.Slice(0, min buffer.Length length), cancellation) }

                  use output = new StringWriter()
                  use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                  let running =
                      ScriptClient.relay "/selected" peer.Connection source output stop.Token

                  let! first = peer.ReadRequest stop.Token |> wait
                  Expect.equal reads 2 "one ordinary lookahead prevents scanning the later quit"
                  Expect.equal peer.PendingRequests 0 "ordinary lookahead stays unsent before the first receipt"
                  do! peer.Notify(Notification.Accepted(Request.id first, "s", "i1", 1L), stop.Token)
                  let! second = peer.ReadRequest stop.Token |> wait

                  match first, second with
                  | Request.Message first, Request.Message second ->
                      Expect.equal (Message.workdir first) (Some "/selected") "first line creates its Session"
                      Expect.isNone (Message.workdir second) "lookahead binds only after creation is confirmed"

                      Expect.equal
                          (Message.selector second)
                          (Message.selector first)
                          "ordinary ordering preserves its Session"
                  | requests -> failtestf "Expected ordered plain messages, got %A" requests

                  let! quit = peer.ReadRequest stop.Token |> wait

                  Expect.equal
                      quit
                      (Request.QuitAgent "quit")
                      "quit is inspected only after the ordinary lookahead advances"

                  do! peer.Notify(Notification.Accepted(Request.id second, "s", "i2", 2L), stop.Token)
                  do! peer.Notify(Notification.Quitting "quit", stop.Token)
                  let! outcome = running |> wait
                  Expect.equal outcome (Ok()) "all prior input and this quit are confirmed"
              }
          testCaseTask "host cancellation during quit dispatch cannot become an elapsed timeout"
          <| fun () ->
              task {
                  use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                  use source = input "{\"kind\":\"quit_agent\",\"id\":\"quit\"}\n"
                  use output = new StringWriter()

                  let connection =
                      { new IClientConnection with
                          member _.Read token =
                              task {
                                  do! Task.Delay(Timeout.Infinite, token)
                                  return None
                              }

                          member _.Send(_, _) =
                              stop.Cancel()
                              Task.FromResult(Ok())

                          member _.Reconnect _ = Task.FromResult(Error "No reconnect.")
                          member _.Close() = Task.CompletedTask }

                  let mutable cancelled = false

                  try
                      let! outcome = ScriptClient.relay "/selected" connection source output stop.Token
                      failtestf "Expected host cancellation, got %A" outcome
                  with :? OperationCanceledException ->
                      cancelled <- true

                  Expect.isTrue cancelled "cancelled acknowledgement deadlines preserve host cancellation"
              }
          testCaseTask "quit requires its own confirmation and preserves explicit refusal"
          <| fun () ->
              task {
                  for sendRefusal, notification in
                      [ true, None
                        false,
                        Some(
                            Notification.Problem
                                { id = Some "quit"
                                  session = None
                                  code = ProblemCode.Refused
                                  text = "quit refused" }
                        )
                        false, Some(Notification.Quitting "another-client") ] do
                      use peer = new ClientConnectionFixture()
                      use source = input "{\"kind\":\"quit_agent\",\"id\":\"quit\"}\n"
                      use output = new StringWriter()
                      use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                      let connection =
                          { new IClientConnection with
                              member _.Read token = peer.Connection.Read token

                              member _.Send(request, token) =
                                  task {
                                      let! sent = peer.Connection.Send(request, token)

                                      return
                                          if sendRefusal then
                                              Error
                                                  { id = Some "quit"
                                                    session = None
                                                    code = ProblemCode.Refused
                                                    text = "quit refused" }
                                          else
                                              sent
                                  }

                              member _.Reconnect token = peer.Connection.Reconnect token
                              member _.Close() = peer.Connection.Close() }

                      let running = ScriptClient.relay "/selected" connection source output stop.Token
                      let! _ = peer.ReadRequest stop.Token |> wait

                      match notification with
                      | Some value -> do! peer.Notify(value, stop.Token)
                      | None -> ()

                      if notification = Some(Notification.Quitting "another-client") then
                          peer.Disconnect()

                      let! outcome = running |> wait

                      match outcome with
                      | Ok() -> failtest "only the matching quitting response confirms shutdown"
                      | Error detail when sendRefusal || notification <> Some(Notification.Quitting "another-client") ->
                          Expect.equal detail "quit refused" "the refusal reaches the caller"
                      | Error detail ->
                          Expect.stringContains detail "before confirming" "another client cannot confirm this quit"
              }
          testCaseTask "relay creates one plain input Session and preserves structured message payloads"
          <| fun () ->
              task {
                  use peer = new ClientConnectionFixture(exposeSubscriptions = true)

                  use source =
                      input
                          "hello\nagain\n{\"kind\":\"message\",\"id\":\"explicit\",\"session\":\"other\",\"text\":\"world\",\"workdir\":\"/explicit\"}\n{\"kind\":\"message\",\"id\":\"existing\",\"session_id\":\"saved-session\",\"text\":\"continue\"}\n{\"kind\":\"message\",\"id\":\"selector\",\"session\":\"saved-selector\",\"text\":\"continue\"}\n"

                  use output = new StringWriter()
                  use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                  let running =
                      ScriptClient.relay "/selected" peer.Connection source output stop.Token

                  let! subscribe = peer.ReadRequest stop.Token |> wait

                  let id, subscribedSelector =
                      match subscribe with
                      | Request.Subscribe(id, Some selector) -> id, selector
                      | request -> failtestf "Expected subscription before the first message, got %A" request

                  do! peer.Notify(Notification.Subscribed(id, Some "canonical"), stop.Token)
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
                          (Some subscribedSelector)
                          "subscription names the first root"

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

                  let! outcome = running |> wait
                  Expect.equal outcome (Ok()) "receipts complete the relay"

                  Expect.equal
                      (output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Length)
                      6
                      "subscription and message receipts reach stdout"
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
                                code = ProblemCode.Refused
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
                  let! outcome = running |> wait
                  Expect.equal outcome (Ok()) "the accepted retry completes the relay"
              }
          testCaseTask "mismatched response types and identities leave a query unconfirmed"
          <| fun () ->
              task {
                  for notification in
                      [ Notification.Accepted("query", "s", "i", 1L)
                        QueryResponseFixtures.notification (
                            "sessions",
                            "other",
                            HostJson.serializeToElement {| entries = [||] |}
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

                      let! failure = failureOf running

                      Expect.isSome failure "only the matching query response can complete admission before disconnect"
              }
          testCaseTask "relay cancels a blocked send when writing or flushing output fails"
          <| fun () ->
              task {
                  for failOnFlush in [ false; true ] do
                      use peer = new ClientConnectionFixture()

                      use source =
                          input (
                              """{"kind":"message","id":"work","session":"main","workdir":"/selected","text":"work"}"""
                              + Environment.NewLine
                          )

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
                                        code = ProblemCode.Refused
                                        text = "status" },
                                  stop.Token
                              )


                          let! reported = failureOf running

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

                  do! entered.Task.WaitAsync(TimeSpan.FromSeconds 3.)

                  do!
                      peer.Notify(
                          Notification.Problem
                              { id = None
                                session = None
                                code = ProblemCode.Refused
                                text = "late event" },
                          stop.Token
                      )


                  let! failure = failureOf running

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

                  let! failure = failureOf running

                  Expect.isSome failure "EOF cannot confirm a missing admission"
                  Expect.equal peer.PendingRequests 0 "the client never resent the action"
              } ]
