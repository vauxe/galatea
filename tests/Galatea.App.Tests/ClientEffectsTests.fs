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
    work.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()

let private awaitTask (work: Task) =
    work.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()

let tests =
    testList
        "client effects/unit"
        [ testCase "synchronous effect results wait for the triggering event's remaining effects"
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
                  | _ -> failtest "unexpected event"

              emit <- TerminalClient.eventHandler (obj ()) (fun () -> true) handle (fun () -> observed.Add "frame")
              emit (ClientEvent.Act(ClientAction.Progress "first"))

              Expect.sequenceEqual
                  observed
                  [ "commit first"; "second effect"; "commit failure"; "frame" ]
                  "effects precede their results"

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
                  | _ -> failtest "unexpected event"

              emit <- TerminalClient.eventHandler (obj ()) (fun () -> running) handle ignore
              emit (ClientEvent.Act(ClientAction.Progress "stop"))
              emit (ClientEvent.Act(ClientAction.Progress "late"))
              Expect.sequenceEqual observed [ "stop" ] "shutdown prevents further commits"

          testCase "ordered sender stays off the dispatcher and rejects a full queue"
          <| fun () ->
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
                              completed.TrySetResult() |> ignore),
                      1,
                      TimeSpan.FromSeconds 3.,
                      CancellationToken.None
                  )

              Expect.isTrue (sender.TrySend(request "first")) "first request accepted"
              await entered.Task
              let started = Stopwatch.StartNew()
              Expect.isTrue (sender.TrySend(request "second")) "one waiting request accepted"
              Expect.isFalse (sender.TrySend(request "third")) "full queue rejects without waiting"
              Expect.isLessThan started.ElapsedMilliseconds 250L "enqueue does not await blocked send"
              release.TrySetResult() |> ignore
              await completed.Task
              Expect.equal (writes.ToArray() |> Array.toList) [ "first"; "second" ] "write order follows admission"

              Expect.equal
                  (outcomes.ToArray() |> Array.map fst |> Array.toList)
                  [ "first"; "second" ]
                  "completion order follows write order"

          testCase "finish rejects new requests and drains accepted writes in order"
          <| fun () ->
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
                      (fun _ request outcome -> outcomes.Enqueue((Request.id request, outcome))),
                      1,
                      TimeSpan.FromSeconds 3.,
                      CancellationToken.None
                  )

              Expect.isTrue (sender.TrySend(request "first")) "first request accepted"
              await entered.Task
              Expect.isTrue (sender.TrySend(request "second")) "queued request accepted"
              let finished = sender.Finish()
              Expect.isFalse finished.IsCompleted "finish waits for blocked write"
              Expect.isFalse (sender.TrySend(request "third")) "finish closes admission"
              Expect.isTrue (obj.ReferenceEquals(finished, sender.Finish())) "finish is idempotent"
              release.TrySetResult() |> ignore
              awaitTask finished
              Expect.equal (writes.ToArray() |> Array.toList) [ "first"; "second" ] "both requests were sent"

              Expect.equal
                  (outcomes.ToArray() |> Array.toList)
                  [ "first", SendOutcome.Sent; "second", SendOutcome.Sent ]
                  "both completions are reported in order"

          testCase "close aborts a blocked write after finish"
          <| fun () ->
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
                      (fun _ _ outcome -> outcomes.Enqueue outcome),
                      1,
                      TimeSpan.FromSeconds 3.,
                      CancellationToken.None
                  )

              Expect.isTrue (sender.TrySend(request "first")) "blocked write accepted"
              await entered.Task
              Expect.isTrue (sender.TrySend(request "second")) "queued write accepted"
              let finished = sender.Finish()
              sender.Close()
              sender.Close()
              awaitTask finished
              Expect.equal (writes.ToArray() |> Array.toList) [ "first" ] "queued write was aborted"
              Expect.isEmpty (outcomes.ToArray()) "abort reports no stale completion"

          testCase "timeout cancels the actual send token and reports the captured connection"
          <| fun () ->
              let entered =
                  TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously)

              let completed =
                  TaskCompletionSource<obj * string * SendOutcome>(TaskCreationOptions.RunContinuationsAsynchronously)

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
                          completed.TrySetResult((actual, Request.id request, outcome)) |> ignore),
                      1,
                      TimeSpan.FromMilliseconds 50.,
                      CancellationToken.None
                  )

              Expect.isTrue (sender.TrySend(request "timeout")) "request accepted"
              let actualToken = await entered.Task
              let actual, id, outcome = await completed.Task
              Expect.isTrue actualToken.IsCancellationRequested "the token passed to Send is cancelled"
              Expect.isTrue (obj.ReferenceEquals(actual, connection)) "failure carries its original connection"
              Expect.equal id "timeout" "failure carries its request"
              Expect.equal outcome SendOutcome.TimedOut "timeout is explicit"

          testCase "preference saves stay off input and retain only the latest waiting snapshot"
          <| fun () ->
              use entered = new ManualResetEventSlim(false)
              use release = new ManualResetEventSlim(false)
              let writes = ConcurrentQueue<string>()
              let outcomes = ConcurrentQueue<string * Result<unit, string>>()

              use saver =
                  new SingleFlightPreferenceSaver<string>(
                      (fun value ->
                          writes.Enqueue value

                          if value = "first" then
                              entered.Set()
                              release.Wait()

                          Ok()),
                      (fun id result -> outcomes.Enqueue((id, result)))
                  )

              try
                  Expect.isTrue (saver.TrySave("id-1", "first")) "first snapshot accepted"
                  Expect.isTrue (entered.Wait(TimeSpan.FromSeconds 5.)) "save worker entered"
                  let started = Stopwatch.StartNew()
                  Expect.isTrue (saver.TrySave("id-2", "second")) "waiting snapshot accepted"
                  Expect.isTrue (saver.TrySave("id-3", "third")) "newer snapshot replaces waiting one"
                  Expect.isLessThan started.ElapsedMilliseconds 250L "input does not wait for disk save"
              finally
                  release.Set()

              awaitTask saver.Completion
              Expect.equal (writes.ToArray() |> Array.toList) [ "first"; "third" ] "writes remain ordered"

              Expect.equal
                  (outcomes.ToArray() |> Array.toList)
                  [ "id-1", Ok(); "id-3", Ok() ]
                  "only written snapshots report correlated results"

          testCase "preference save failures carry identity and a later save can run"
          <| fun () ->
              let outcomes = ConcurrentQueue<string * Result<unit, string>>()

              use saver =
                  new SingleFlightPreferenceSaver<string>(
                      (fun value ->
                          if value = "bad" then
                              failwith "disk failed"

                          Ok()),
                      (fun id result -> outcomes.Enqueue((id, result)))
                  )

              Expect.isTrue (saver.TrySave("bad-id", "bad")) "failed save accepted"
              awaitTask saver.Completion
              Expect.isTrue (saver.TrySave("good-id", "good")) "next save accepted"
              awaitTask saver.Completion

              Expect.equal
                  (outcomes.ToArray() |> Array.toList)
                  [ "bad-id", Error "disk failed"; "good-id", Ok() ]
                  "save exception becomes an identified result"

          testCase "blocked preference callback does not block admission or close"
          <| fun () ->
              use callbackEntered = new ManualResetEventSlim(false)
              use releaseCallback = new ManualResetEventSlim(false)

              use saver =
                  new SingleFlightPreferenceSaver<string>(
                      (fun _ -> Ok()),
                      (fun _ _ ->
                          callbackEntered.Set()
                          releaseCallback.Wait())
                  )

              Expect.isTrue (saver.TrySave("id-1", "first")) "first snapshot accepted"
              Expect.isTrue (callbackEntered.Wait(TimeSpan.FromSeconds 5.)) "callback entered"

              let admissionAndClose =
                  Task.Run(fun () ->
                      let started = Stopwatch.StartNew()
                      let accepted = saver.TrySave("id-2", "second")
                      saver.Close()
                      accepted, started.ElapsedMilliseconds)

              try
                  Expect.isTrue
                      (admissionAndClose.Wait(TimeSpan.FromSeconds 1.))
                      "callback must not hold the saver gate"

                  let accepted, elapsed = admissionAndClose.Result
                  Expect.isTrue accepted "a newer snapshot can be admitted while callback waits"
                  Expect.isLessThan elapsed 250L "admission and close do not wait for callback"
                  awaitTask saver.Completion
              finally
                  releaseCallback.Set()

          testCase "closing preference saver never waits for disk and drops pending and late results"
          <| fun () ->
              use entered = new ManualResetEventSlim(false)
              use release = new ManualResetEventSlim(false)
              use exited = new ManualResetEventSlim(false)
              let writes = ConcurrentQueue<string>()
              let outcomes = ConcurrentQueue<string>()

              use saver =
                  new SingleFlightPreferenceSaver<string>(
                      (fun value ->
                          writes.Enqueue value
                          entered.Set()
                          release.Wait()
                          exited.Set()
                          Ok()),
                      (fun id _ -> outcomes.Enqueue id)
                  )

              try
                  Expect.isTrue (saver.TrySave("id-1", "first")) "first snapshot accepted"
                  Expect.isTrue (entered.Wait(TimeSpan.FromSeconds 5.)) "save worker entered"
                  Expect.isTrue (saver.TrySave("id-2", "second")) "waiting snapshot accepted"
                  let started = Stopwatch.StartNew()
                  saver.Close()
                  awaitTask saver.Completion
                  Expect.isLessThan started.ElapsedMilliseconds 250L "close does not wait for disk"
                  Expect.isFalse (saver.TrySave("id-3", "third")) "closed saver refuses new work"
              finally
                  release.Set()

              Expect.isTrue (exited.Wait(TimeSpan.FromSeconds 5.)) "disk helper returned"
              Thread.Sleep 50
              Expect.equal (writes.ToArray() |> Array.toList) [ "first" ] "pending save was dropped"
              Expect.isEmpty (outcomes.ToArray()) "late result was suppressed"

          testCase "clipboard admits one operation and closing never waits for blocked copy"
          <| fun () ->
              use entered = new ManualResetEventSlim(false)
              use release = new ManualResetEventSlim(false)

              let called =
                  TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

              use clipboard =
                  new SingleFlightClipboard(
                      (fun _ ->
                          entered.Set()
                          release.Wait()
                          Ok()),
                      (fun _ _ _ -> called.TrySetResult() |> ignore)
                  )

              Expect.isTrue (clipboard.TryCopy("one", "session-a", "text")) "first copy accepted"
              Expect.isTrue (entered.Wait(TimeSpan.FromSeconds 5.)) "copy worker entered"
              Expect.isFalse (clipboard.TryCopy("two", "session-b", "later")) "busy copy is rejected"
              let started = Stopwatch.StartNew()
              clipboard.Close()
              Expect.isLessThan started.ElapsedMilliseconds 250L "close does not await clipboard helper"
              Expect.isFalse (clipboard.TryCopy("three", "session-a", "late")) "closed clipboard rejects input"
              release.Set()
              clipboard.Completion.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()
              Expect.isFalse called.Task.IsCompleted "late result has no callback"

          testCase "clipboard completion carries operation and owner and releases busy state"
          <| fun () ->
              let completed =
                  TaskCompletionSource<string * string * Result<unit, string>>(
                      TaskCreationOptions.RunContinuationsAsynchronously
                  )

              use clipboard =
                  new SingleFlightClipboard(
                      (fun _ -> Error "clipboard failed"),
                      (fun operationId owner result -> completed.TrySetResult((operationId, owner, result)) |> ignore)
                  )

              Expect.isTrue (clipboard.TryCopy("operation-1", "session-a", "text")) "copy accepted"

              Expect.equal
                  (await completed.Task)
                  ("operation-1", "session-a", Error "clipboard failed")
                  "result retains owner and operation identity"

              Expect.isTrue (clipboard.TryCopy("operation-2", "session-b", "text")) "busy state clears" ]
