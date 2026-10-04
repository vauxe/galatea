namespace Galatea.App

open System
open System.Diagnostics
open System.IO
open System.Net.Http
open System.Net.Http.Headers
open System.Text
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Protocol

/// Shared local HTTP communication for terminal and script clients.
type Connection
    private
    (
        client: HttpClient,
        events: HttpResponseMessage,
        stream: Stream,
        reconnect: CancellationToken -> Task<IClientConnection>
    ) =
    static let maximumBytes = 1_048_576
    let lifetime = new CancellationTokenSource()
    let token = lifetime.Token
    let writeGate = new SemaphoreSlim(1, 1)
    // Each decoded message is bounded by maximumBytes. A full queue stops reads.
    let incoming =
        Channel.CreateBounded<Notification>(BoundedChannelOptions(8, FullMode = BoundedChannelFullMode.Wait))

    let mutable closed = 0
    let completionGate = obj ()
    let mutable sending = false
    let mutable eventsEnded = false
    let mutable eventFailure: exn option = None

    let completeIncoming () =
        // An event-stream failure must still allow an in-flight POST receipt.
        if eventsEnded && not sending then
            match eventFailure with
            | Some error -> incoming.Writer.TryComplete error |> ignore
            | None -> incoming.Writer.TryComplete() |> ignore

    let finishEvents failure =
        lock completionGate (fun () ->
            eventsEnded <- true
            eventFailure <- failure
            completeIncoming ())

    let receive =
        task {
            try
                let reader = LineReader(stream, maximumBytes)
                let mutable reading = true

                while reading do
                    let! packet = reader.Read token

                    match packet with
                    | None -> reading <- false
                    | Some(Ok line) when String.IsNullOrWhiteSpace line -> ()
                    | Some packet ->
                        match packet |> Result.bind (ClientProtocol.decode maximumBytes) with
                        | Ok notification -> do! incoming.Writer.WriteAsync(notification, token)
                        | Error detail -> raise (InvalidDataException detail)

                finishEvents None
            with
            | :? OperationCanceledException when token.IsCancellationRequested -> finishEvents None
            | error -> finishEvents (Some error)
        }

    static member private Matches(request, notification) =
        let id = Request.id request

        match request, notification with
        | _, Notification.Problem problem -> problem.id = Some id
        | (Request.Message _ | Request.Control _), Notification.Accepted(received, _, _, _) -> received = id
        | Request.Sessions _, Notification.Query("sessions", received, _)
        | Request.Recall _, Notification.Query("recall", received, _)
        | Request.Workspace _, Notification.Query("workspace", received, _)
        | Request.Settings _, Notification.Query("settings", received, _)
        | Request.Rename _, Notification.Query("renamed", received, _) -> received = id
        | _ -> false

    static member private Post(client: HttpClient, request, cancellation: CancellationToken) =
        task {
            use timeout = CancellationTokenSource.CreateLinkedTokenSource cancellation
            timeout.CancelAfter(TimeSpan.FromSeconds 10.)

            use body =
                new StringContent(ClientProtocol.encode request, UTF8Encoding(false), "application/json")

            use message = new HttpRequestMessage(HttpMethod.Post, "request", Content = body)
            use! response = client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            response.EnsureSuccessStatusCode() |> ignore
            let! text = HttpBody.readUtf8 maximumBytes response.Content timeout.Token

            match ClientProtocol.decode maximumBytes text with
            | Ok notification when Connection.Matches(request, notification) -> return notification
            | Ok _ -> return raise (InvalidDataException "Backend response does not match the request.")
            | Error detail -> return raise (InvalidDataException detail)
        }

    interface IClientConnection with
        member _.Read cancellation =
            task {
                try
                    let! notification = incoming.Reader.ReadAsync cancellation
                    return Some(Ok notification)
                with :? ChannelClosedException as error ->
                    return
                        error.InnerException
                        |> Option.ofObj
                        |> Option.map (fun failure -> Error failure.Message)
            }

        member _.Send(request, cancellation) =
            task {
                if Encoding.UTF8.GetByteCount(ClientProtocol.encode request) > maximumBytes then
                    return
                        Error
                            { id = Some(Request.id request)
                              text = "Request exceeds its byte limit." }
                else
                    use stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, token)
                    do! writeGate.WaitAsync stop.Token

                    try
                        lock completionGate (fun () ->
                            if eventsEnded then
                                raise (IOException "Backend event stream has closed.")

                            sending <- true)

                        try
                            let! notification = Connection.Post(client, request, stop.Token)
                            do! incoming.Writer.WriteAsync(notification, stop.Token)
                            return Ok()
                        finally
                            lock completionGate (fun () ->
                                sending <- false
                                completeIncoming ())
                    finally
                        writeGate.Release() |> ignore
            }

        member _.Reconnect cancellation = reconnect cancellation

        member _.Close() =
            task {
                if Interlocked.Exchange(&closed, 1) = 0 then
                    lifetime.Cancel()
                    events.Dispose()
                    client.Dispose()
                    incoming.Writer.TryComplete() |> ignore
                    do! receive
                    lifetime.Dispose()
            }

    static member private Open(endpoint: BackendEndpoint, reconnect, cancellation: CancellationToken) =
        task {
            let handler =
                new HttpClientHandler(AllowAutoRedirect = false, UseCookies = false, UseProxy = false)

            let client =
                new HttpClient(handler, true, BaseAddress = Uri(endpoint.endpoint), Timeout = Timeout.InfiniteTimeSpan)

            client.DefaultRequestHeaders.Authorization <- AuthenticationHeaderValue("Bearer", endpoint.accessKey)

            try
                let id = Guid.NewGuid().ToString("N")

                let request =
                    Request.Sessions(
                        id,
                        { SessionsQuery.empty with
                            page_size = Some 1 }
                    )

                let! ready = Connection.Post(client, request, cancellation)

                match ready with
                | Notification.Problem problem -> raise (InvalidOperationException problem.text)
                | _ -> ()

                let! events = client.GetAsync("events", HttpCompletionOption.ResponseHeadersRead, cancellation)

                try
                    events.EnsureSuccessStatusCode() |> ignore

                    let mediaType =
                        events.Content.Headers.ContentType
                        |> Option.ofObj
                        |> Option.bind (fun contentType -> contentType.MediaType |> Option.ofObj)

                    if mediaType <> Some "application/x-ndjson" then
                        invalidOp "Backend event stream has an invalid content type."

                    let! stream = events.Content.ReadAsStreamAsync cancellation
                    return new Connection(client, events, stream, reconnect) :> IClientConnection
                with error ->
                    events.Dispose()
                    return raise error
            with error ->
                client.Dispose()
                return raise error
        }

    static member Connect(directory: string, start: unit -> ProcessStartInfo, cancellation: CancellationToken) =
        task {
            use timeout = CancellationTokenSource.CreateLinkedTokenSource cancellation
            timeout.CancelAfter(TimeSpan.FromSeconds 15.)
            let mutable child: Process option = None
            let mutable diagnostics: Task<string> option = None
            let mutable connected = None
            let mutable failure = "Backend did not become ready."
            let mutable lostOwnerAt: DateTime option = None

            try
                try
                    while connected.IsNone do
                        timeout.Token.ThrowIfCancellationRequested()

                        try
                            match BackendDiscovery.read directory with
                            | None -> ()
                            | Some endpoint ->
                                let! connection =
                                    Connection.Open(
                                        endpoint,
                                        (fun token -> Connection.Connect(directory, start, token)),
                                        timeout.Token
                                    )

                                connected <- Some connection
                        with
                        | :? HttpRequestException as error -> failure <- error.Message
                        | :? IOException as error -> failure <- error.Message
                        | :? OperationCanceledException when not timeout.IsCancellationRequested ->
                            failure <- "Backend readiness request timed out."

                        if connected.IsNone then
                            let restart =
                                match child with
                                | None -> true
                                | Some value when value.HasExited && (value.ExitCode = 75 || value.ExitCode = 0) ->
                                    match lostOwnerAt with
                                    | None ->
                                        lostOwnerAt <- Some DateTime.UtcNow
                                        false
                                    | Some since -> DateTime.UtcNow - since >= TimeSpan.FromSeconds 1.
                                | Some value when value.HasExited ->
                                    let detail =
                                        diagnostics
                                        |> Option.map (fun task -> task.GetAwaiter().GetResult())
                                        |> Option.defaultValue ""

                                    let detail =
                                        if String.IsNullOrWhiteSpace detail then
                                            "See " + Path.Combine(directory, "host.log") + "."
                                        else
                                            detail.Trim()

                                    raise (InvalidOperationException("Cannot start the backend: " + detail))
                                | _ -> false

                            if restart then
                                child |> Option.iter _.Dispose()
                                lostOwnerAt <- None
                                let info = start ()
                                info.UseShellExecute <- false
                                info.CreateNoWindow <- true
                                info.RedirectStandardInput <- true
                                info.RedirectStandardOutput <- true
                                info.RedirectStandardError <- true

                                let launched =
                                    Process.Start info
                                    |> Option.ofObj
                                    |> Option.defaultWith (fun () -> invalidOp "Cannot start the backend.")

                                child <- Some launched
                                launched.StandardInput.Close()
                                launched.StandardOutput.Close()

                                diagnostics <-
                                    Some(
                                        task {
                                            let buffer = Array.zeroCreate<char> 4096
                                            let mutable tail = ""
                                            let mutable reading = true

                                            while reading do
                                                let! count = launched.StandardError.ReadAsync(buffer.AsMemory())

                                                if count = 0 then
                                                    reading <- false
                                                else
                                                    tail <- tail + String(buffer, 0, count)

                                                    if tail.Length > 16384 then
                                                        tail <- tail.Substring(tail.Length - 16384)

                                            return tail
                                        }
                                    )

                            do! Task.Delay(50, timeout.Token)

                    return connected.Value
                with :? OperationCanceledException when not cancellation.IsCancellationRequested ->
                    return raise (TimeoutException("Cannot connect to the backend: " + failure))
            finally
                child |> Option.iter _.Dispose()
        }
