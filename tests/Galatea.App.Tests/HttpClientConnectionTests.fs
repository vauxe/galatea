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

let private wait (work: Task<'a>) =
    work.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()

let private waitUnit (work: Task) =
    work.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()

let private query id =
    Request.Sessions(id, SessionsQuery.empty)

let private queryReply kind id =
    use body = JsonDocument.Parse "{\"entries\":[],\"cursor\":null}"

    (if kind = "history" then
         HistoryResponseFixtures.notification (id, body.RootElement.Clone())
     else
         QueryResponseFixtures.notification (kind, id, body.RootElement.Clone()))

type private Backend() =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-connection-" + Guid.NewGuid().ToString("N"))

    let listener = new HttpListener()
    let requests = Channel.CreateUnbounded<HttpListenerContext * string>()

    let events =
        TaskCompletionSource<HttpListenerResponse>(TaskCreationOptions.RunContinuationsAsynchronously)

    let mutable initialized = false
    let mutable redirected = 0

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
                        respond context.Response (queryReply "sessions" id)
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
        BackendDiscovery.publish directory discovery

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

    member _.Connect cancellation =
        HttpClientConnection.Attach(directory, cancellation)

    member _.NextRequest cancellation =
        requests.Reader.ReadAsync(cancellation).AsTask()

    member _.CloseEvents() = (events.Task |> wait).Close()
    member _.Respond(context: HttpListenerContext, notification) = respond context.Response notification
    member _.Redirected = Volatile.Read(&redirected)

    member _.Redirect(context: HttpListenerContext) =
        context.Response.StatusCode <- 307
        context.Response.RedirectLocation <- discovery.endpoint + "redirect"
        context.Response.Close()

    interface IDisposable with
        member _.Dispose() =
            listener.Close()
            accepting |> waitUnit
            BackendDiscovery.remove directory discovery.instance
            Directory.Delete(directory, true)

let private withConnection action =
    use backend = new Backend()
    use stop = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
    let connection = backend.Connect stop.Token |> wait

    try
        action backend connection stop.Token
    finally
        connection.Close() |> waitUnit

let tests =
    testList
        "HTTP client connection/integration"
        [ testCase "event EOF waits for the independently pending HTTP receipt"
          <| fun () ->
              withConnection (fun backend connection cancellation ->
                  let request =
                      Protocol.decode
                          1_048_576
                          "{\"kind\":\"message\",\"id\":\"message\",\"session\":\"s\",\"text\":\"work\"}"
                      |> Result.defaultWith (fun error -> failtestf "%A" error)

                  let sending = connection.Send(request, cancellation)
                  let context, id = backend.NextRequest cancellation |> wait
                  let reading = connection.Read cancellation
                  backend.CloseEvents()

                  let prematurelyClosed =
                      try
                          reading.WaitAsync(TimeSpan.FromMilliseconds 100.).GetAwaiter().GetResult()
                          |> ignore

                          true
                      with :? TimeoutException ->
                          false

                  Expect.isFalse prematurelyClosed "event EOF cannot discard an independent response"
                  backend.Respond(context, Notification.Accepted(id, "s", "input", 1L))
                  Expect.equal (sending |> wait) (Ok()) "the pending HTTP response completes"

                  match reading |> wait with
                  | Some(Ok(Notification.Accepted(received, "s", "input", 1L))) ->
                      Expect.equal received id "the matching response precedes EOF"
                  | result -> failtestf "Expected the matching response, got %A" result

                  Expect.isNone (connection.Read cancellation |> wait) "EOF follows the final response")
          testCase "quit agent bypasses a pending HTTP request and both receipts precede EOF"
          <| fun () ->
              withConnection (fun backend connection cancellation ->
                  let sending = connection.Send(query "held", cancellation)
                  let held, heldId = backend.NextRequest cancellation |> wait
                  let quitting = connection.Send(Request.QuitAgent "quit", cancellation)
                  let quit, quitId = backend.NextRequest cancellation |> wait
                  Expect.equal quitId "quit" "shutdown reaches the host before the held response"
                  backend.CloseEvents()
                  backend.Respond(quit, Notification.Quitting quitId)
                  Expect.equal (quitting |> wait) (Ok()) "shutdown receipt arrives"

                  Expect.equal
                      (connection.Read cancellation |> wait)
                      (Some(Ok(Notification.Quitting quitId)))
                      "first receipt"

                  let reading = connection.Read cancellation
                  backend.Respond(held, queryReply "sessions" heldId)
                  Expect.equal (sending |> wait) (Ok()) "ordinary response still completes"
                  Expect.isSome (reading |> wait) "second receipt survives event EOF"
                  Expect.isNone (connection.Read cancellation |> wait) "EOF follows both receipts")
          testCase "HTTP responses must match both request kind and ID"
          <| fun () ->
              for kind, id in [ "history", "query"; "sessions", "other" ] do
                  withConnection (fun backend connection cancellation ->
                      let sending = connection.Send(query "query", cancellation)
                      let context, _ = backend.NextRequest cancellation |> wait
                      backend.Respond(context, queryReply kind id)

                      Expect.throwsT<InvalidDataException>
                          (fun () -> sending |> wait |> ignore)
                          "a different response cannot acknowledge this request")
          testCase "HTTP redirects cannot forward discovered credentials"
          <| fun () ->
              withConnection (fun backend connection cancellation ->
                  let sending = connection.Send(query "query", cancellation)
                  let context, _ = backend.NextRequest cancellation |> wait
                  backend.Redirect context

                  Expect.throwsT<HttpRequestException>
                      (fun () -> sending |> wait |> ignore)
                      "redirects fail at the original endpoint"

                  Expect.equal backend.Redirected 0 "the redirect target received no request") ]
