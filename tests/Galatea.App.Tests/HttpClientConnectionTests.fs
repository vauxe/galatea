module Galatea.App.HttpClientConnectionTests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Expecto
open Galatea.Protocol
open Galatea.App.Transport

let private wait (work: Task<'a>) =
    task { return! work.WaitAsync(TimeSpan.FromSeconds 5.) }

let private waitUnit (work: Task) =
    task { return! work.WaitAsync(TimeSpan.FromSeconds 5.) }

let private query id =
    Request.Sessions(id, SessionsQuery.empty)

let private queryReply kind id =
    use body = JsonDocument.Parse "{\"entries\":[]}"

    (if kind = "history" then
         HistoryResponseFixtures.notification (id, body.RootElement.Clone())
     else
         QueryResponseFixtures.notification (kind, id, body.RootElement.Clone()))

type private Backend(?readinessProblem: string) =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-connection-" + Guid.NewGuid().ToString("N"))

    let listener = new HttpListener()
    let requests = Channel.CreateUnbounded<HttpListenerContext * string>()

    let events =
        TaskCompletionSource<HttpListenerResponse>(TaskCreationOptions.RunContinuationsAsynchronously)

    let mutable initialized = false
    let mutable redirected = 0
    let mutable publication: Publication option = None

    let discovery =
        use reservation = new TcpListener(IPAddress.Loopback, 0)
        reservation.Start()
        let port = (reservation.LocalEndpoint :?> IPEndPoint).Port

        { instance = Guid.NewGuid().ToString("N")
          endpoint = $"http://127.0.0.1:{port}/"
          accessKey = String.replicate 64 "a" }

    let respond (response: HttpListenerResponse) notification =
        let bytes = Encoding.UTF8.GetBytes(Protocol.encode notification)
        response.ContentType <- "application/json"
        response.ContentLength64 <- int64 bytes.Length
        response.OutputStream.Write bytes
        response.Close()

    let handle (context: HttpListenerContext) =
        task {
            try
                let path =
                    context.Request.Url
                    |> Option.ofObj
                    |> Option.map _.AbsolutePath
                    |> Option.defaultValue ""

                Expect.equal
                    context.Request.Headers["Authorization"]
                    ("Bearer " + discovery.accessKey)
                    "discovered credentials accompany local requests"

                match context.Request.HttpMethod, path with
                | "GET", "/events" ->
                    context.Response.ContentType <- "application/x-ndjson"
                    context.Response.SendChunked <- true
                    events.TrySetResult context.Response |> ignore
                    context.Response.OutputStream.WriteByte 10uy
                    context.Response.OutputStream.Flush()
                | _, "/redirect" ->
                    Interlocked.Increment(&redirected) |> ignore
                    respond context.Response (queryReply "sessions" "query")
                | "POST", "/request" ->
                    use reader = new StreamReader(context.Request.InputStream)
                    let! body = reader.ReadToEndAsync()
                    use document = JsonDocument.Parse body
                    let packet = document.RootElement

                    let id =
                        packet.GetProperty("id").GetString() |> Option.ofObj |> Option.defaultValue ""

                    if initialized then
                        do! requests.Writer.WriteAsync((context, id))
                    else
                        Expect.equal (packet.GetProperty("kind").GetString()) "sessions" "readiness is read-only"
                        Expect.equal (packet.GetProperty("page_size").GetInt32()) 1 "readiness bounds its result"
                        initialized <- true

                        let reply =
                            match readinessProblem with
                            | Some detail ->
                                Notification.Problem
                                    { id = Some id
                                      session = None
                                      code = ProblemCode.Refused
                                      text = detail }
                            | None -> queryReply "sessions" id

                        respond context.Response reply
                | _ ->
                    context.Response.StatusCode <- 404
                    context.Response.Close()
            with error ->
                requests.Writer.TryComplete error |> ignore
                context.Response.Abort()
        }

    do
        listener.Prefixes.Add discovery.endpoint
        listener.Start()

        publication <-
            BackendDiscovery.publish directory (HostRecord.Shared discovery)
            |> Result.defaultWith failtest
            |> Some

    let accepting =
        task {
            try
                while listener.IsListening do
                    let! context = listener.GetContextAsync()
                    handle context |> ignore
            with error ->
                if listener.IsListening then
                    requests.Writer.TryComplete error |> ignore
        }

    member _.Directory = directory
    member _.EventsOpened = events.Task.IsCompleted

    member _.RemoveDiscovery() =
        publication |> Option.iter (fun record -> (record :> IDisposable).Dispose())
        publication <- None

    member _.Connect cancellation =
        HttpClientConnection.Attach(directory, None, cancellation)

    member _.NextRequest cancellation =
        requests.Reader.ReadAsync(cancellation).AsTask()

    member _.CloseEvents() =
        task {
            let! awaited1 = events.Task |> wait
            return (awaited1).Close()
        }

    member _.Respond(context: HttpListenerContext, notification) = respond context.Response notification
    member _.Redirected = Volatile.Read(&redirected)

    member _.Redirect(context: HttpListenerContext) =
        context.Response.StatusCode <- 307
        context.Response.RedirectLocation <- discovery.endpoint + "redirect"
        context.Response.Close()

    interface IAsyncDisposable with
        member _.DisposeAsync() =
            ValueTask(
                task {
                    listener.Close()
                    do! accepting |> waitUnit
                    publication |> Option.iter (fun record -> (record :> IDisposable).Dispose())
                    return Directory.Delete(directory, true)
                }
                :> Task
            )

let private withConnection action =
    task {
        use backend = new Backend()
        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
        let! connection = backend.Connect stop.Token |> wait
        let connection = connection |> Result.defaultWith failtest

        return!
            (Galatea.TestSupport.withAsyncCleanup
                (fun () -> task { return! action backend connection stop.Token })
                (fun () -> task { return! connection.Close() |> waitUnit }))
    }

let tests =
    testList
        "HTTP client connection/integration"
        [ testCaseTask "absent shared host is a refusal without creating application data"
          <| fun () ->
              task {
                  let directory =
                      Path.Combine(Path.GetTempPath(), "galatea-absent-" + Guid.NewGuid().ToString("N"))

                  let! outcome = HttpClientConnection.Attach(directory, None, CancellationToken.None) |> wait

                  match outcome with
                  | Error detail -> Expect.stringContains detail "No shared host was found" "actionable refusal"
                  | Ok connection ->
                      do! connection.Close()
                      failtest "Missing discovery cannot create a client connection."

                  Expect.isFalse (Directory.Exists directory) "opening does not create a host or data directory"
              }
          testCaseTask "readiness refusal does not open an event stream"
          <| fun () ->
              task {
                  use backend = new Backend(readinessProblem = "Host admission is closed.")
                  let! outcome = backend.Connect CancellationToken.None |> wait

                  Expect.equal
                      (outcome |> Result.map ignore)
                      (Error "Host admission is closed.")
                      "typed refusal keeps diagnostics"

                  Expect.isFalse backend.EventsOpened "refused attachment acquires no event-stream resource"
              }
          testCaseTask "reconnect reports missing discovery as a refusal"
          <| fun () ->
              task {
                  do!
                      withConnection (fun backend connection cancellation ->
                          task {
                              backend.RemoveDiscovery()
                              let! outcome = connection.Reconnect cancellation |> wait
                              Expect.isError outcome "reconnect uses the same expected-refusal boundary"
                          })
              }
          testCaseTask "event EOF waits for the independently pending HTTP receipt"
          <| fun () ->
              task {
                  do!
                      withConnection (fun backend connection cancellation ->
                          task {
                              let request =
                                  Protocol.decode
                                      1_048_576
                                      "{\"kind\":\"message\",\"id\":\"message\",\"session\":\"s\",\"text\":\"work\"}"
                                  |> Result.defaultWith (fun error -> failtestf "%A" error)

                              let sending = connection.Send(request, cancellation)
                              let! context, id = backend.NextRequest cancellation |> wait
                              let reading = connection.Read cancellation
                              do! backend.CloseEvents()

                              let! prematurelyClosed =
                                  task {
                                      try
                                          let! awaited3 = reading.WaitAsync(TimeSpan.FromMilliseconds 100.)
                                          awaited3 |> ignore
                                          return true
                                      with :? TimeoutException ->
                                          return false
                                  }

                              Expect.isFalse prematurelyClosed "event EOF cannot discard an independent response"
                              backend.Respond(context, Notification.Accepted(id, "s", "input", 1L))
                              let! awaited6 = sending |> wait
                              Expect.equal (awaited6) (Ok()) "the pending HTTP response completes"
                              let! awaited7 = reading |> wait

                              match awaited7 with
                              | Some(Ok(Notification.Accepted(received, "s", "input", 1L))) ->
                                  Expect.equal received id "the matching response precedes EOF"
                              | result -> failtestf "Expected the matching response, got %A" result

                              let! awaited8 = connection.Read cancellation |> wait
                              return Expect.isNone (awaited8) "EOF follows the final response"
                          })

              }
          testCaseTask "quit agent bypasses a pending HTTP request and both receipts precede EOF"
          <| fun () ->
              task {
                  do!
                      withConnection (fun backend connection cancellation ->
                          task {
                              let sending = connection.Send(query "held", cancellation)
                              let! held, heldId = backend.NextRequest cancellation |> wait
                              let quitting = connection.Send(Request.QuitAgent "quit", cancellation)
                              let! quit, quitId = backend.NextRequest cancellation |> wait
                              Expect.equal quitId "quit" "shutdown reaches the host before the held response"
                              do! backend.CloseEvents()
                              backend.Respond(quit, Notification.Quitting quitId)
                              let! awaited12 = quitting |> wait
                              Expect.equal (awaited12) (Ok()) "shutdown receipt arrives"
                              let! awaited13 = connection.Read cancellation |> wait
                              Expect.equal (awaited13) (Some(Ok(Notification.Quitting quitId))) "first receipt"
                              let reading = connection.Read cancellation
                              backend.Respond(held, queryReply "sessions" heldId)
                              let! awaited14 = sending |> wait
                              Expect.equal (awaited14) (Ok()) "ordinary response still completes"
                              let! awaited15 = reading |> wait
                              Expect.isSome (awaited15) "second receipt survives event EOF"
                              let! awaited16 = connection.Read cancellation |> wait
                              return Expect.isNone (awaited16) "EOF follows both receipts"
                          })

              }
          testCaseTask "HTTP responses must match both request kind and ID"
          <| fun () ->
              task {
                  for kind, id in [ "history", "query"; "sessions", "other" ] do
                      do!
                          withConnection (fun backend connection cancellation ->
                              task {
                                  let sending = connection.Send(query "query", cancellation)
                                  let! context, _ = backend.NextRequest cancellation |> wait
                                  backend.Respond(context, queryReply kind id)

                                  do!
                                      (Galatea.TestSupport.throwsTask<InvalidDataException>
                                          (fun () ->
                                              task {
                                                  let! _ = sending |> wait
                                                  return ()
                                              })
                                          "a different response cannot acknowledge this request")
                              })

              }
          testCaseTask "HTTP redirects cannot forward discovered credentials"
          <| fun () ->
              task {
                  do!
                      withConnection (fun backend connection cancellation ->
                          task {
                              let sending = connection.Send(query "query", cancellation)
                              let! context, _ = backend.NextRequest cancellation |> wait
                              backend.Redirect context

                              do!
                                  (Galatea.TestSupport.throwsTask<HttpRequestException>
                                      (fun () ->
                                          task {
                                              let! _ = sending |> wait
                                              return ()
                                          })
                                      "redirects fail at the original endpoint")

                              return Expect.equal backend.Redirected 0 "the redirect target received no request"
                          })

              } ]
