namespace Galatea.App

open System
open System.IO
open System.Net.Http
open System.Net.Http.Headers
open System.Text
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Protocol

/// Shared local HTTP communication for terminal and script clients.
type HttpClientConnection
    private
    (
        client: HttpClient,
        events: HttpResponseMessage,
        stream: Stream,
        reconnect: CancellationToken -> Task<Result<IClientConnection, string>>
    ) =
    static let maximumBytes = ClientLimits.maxObjectUtf8Bytes
    let lifetime = new CancellationTokenSource()
    let token = lifetime.Token
    let writeGate = new SemaphoreSlim(1, 1)
    // Each decoded message is bounded by maximumBytes. A full queue stops reads.
    let incoming =
        Channel.CreateBounded<Notification>(BoundedChannelOptions(8, FullMode = BoundedChannelFullMode.Wait))

    let mutable closed = 0
    let completionGate = obj ()
    let mutable sending = 0
    let mutable eventsEnded = false
    let mutable eventFailure: exn option = None

    let completeIncoming () =
        // An event-stream failure must still allow an in-flight POST receipt.
        if eventsEnded && sending = 0 then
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
            // boundary: Background SSE reader completes the incoming channel with any stream or decode error.
            | error -> finishEvents (Some error)
        }

    /// Like a standalone request, a host response has no deadline beyond the caller's cancellation.
    /// A correlated problem answers the request whatever its HTTP status.
    static member private Post(client: HttpClient, request, encoded: string, cancellation: CancellationToken) =
        task {
            use body = new StringContent(encoded, UTF8Encoding(false), "application/json")

            use message = new HttpRequestMessage(HttpMethod.Post, "request", Content = body)
            use! response = client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellation)
            let! text = HttpBody.readUtf8 maximumBytes response.Content cancellation

            match ClientProtocol.decode maximumBytes text with
            | Ok notification when Response.matches request notification -> return notification
            | _ when not response.IsSuccessStatusCode ->
                return
                    raise (
                        HttpRequestException(
                            $"Backend answered HTTP %d{int response.StatusCode}.",
                            null,
                            Nullable response.StatusCode
                        )
                    )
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
                let encoded = ClientProtocol.encode request

                if Encoding.UTF8.GetByteCount encoded > maximumBytes then
                    return
                        Error
                            { id = Some(Request.id request)
                              session = None
                              code = ProblemCode.TooLarge
                              text = "Request exceeds its byte limit." }
                else
                    use stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, token)

                    let urgent =
                        match request with
                        | Request.QuitAgent _ -> true
                        | _ -> false

                    if not urgent then
                        do! writeGate.WaitAsync stop.Token

                    try
                        lock completionGate (fun () ->
                            if eventsEnded then
                                raise (IOException "Backend event stream has closed.")

                            sending <- sending + 1)

                        try
                            let! notification = HttpClientConnection.Post(client, request, encoded, stop.Token)
                            do! incoming.Writer.WriteAsync(notification, stop.Token)
                            return Ok()
                        finally
                            lock completionGate (fun () ->
                                sending <- sending - 1
                                completeIncoming ())
                    finally
                        if not urgent then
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

                let! ready = HttpClientConnection.Post(client, request, ClientProtocol.encode request, cancellation)

                match ready with
                | Notification.Problem problem ->
                    client.Dispose()
                    return Error problem.text
                | _ ->
                    let! events = client.GetAsync("events", HttpCompletionOption.ResponseHeadersRead, cancellation)

                    try
                        events.EnsureSuccessStatusCode() |> ignore

                        let mediaType =
                            events.Content.Headers.ContentType
                            |> Option.ofObj
                            |> Option.bind (fun contentType -> contentType.MediaType |> Option.ofObj)

                        if mediaType <> Some "application/x-ndjson" then
                            raise (InvalidDataException "Backend event stream has an invalid content type.")

                        let! stream = events.Content.ReadAsStreamAsync cancellation
                        return Ok(new HttpClientConnection(client, events, stream, reconnect) :> IClientConnection)
                    with error ->
                        events.Dispose()
                        return raise error
            with error ->
                client.Dispose()
                return raise error
        }

    /// Attaches to a shared host of `directory`: the one whose instance starts with `instance`, or the only one.
    static member Attach(directory: string, instance: string option, cancellation: CancellationToken) =
        task {
            use timeout = CancellationTokenSource.CreateLinkedTokenSource cancellation
            timeout.CancelAfter(TimeSpan.FromSeconds 15.)

            match BackendDiscovery.list directory |> Result.map (BackendDiscovery.select instance) with
            | Error detail -> return Error detail
            | Ok(Error None) ->
                return
                    Error(
                        match instance with
                        | Some wanted -> sprintf "No shared host %s is running for %s." wanted directory
                        | None ->
                            sprintf
                                "No shared host was found for %s. Start galatea serve, then use galatea open with the same user and GALATEA_HOME."
                                directory
                    )
            | Ok(Error(Some hosts)) ->
                return
                    Error(
                        sprintf
                            "Several shared hosts are running for %s. Choose one with galatea open <instance>:\n%s"
                            directory
                            hosts
                    )
            | Ok(Ok endpoint) ->
                try
                    return!
                        HttpClientConnection.Open(
                            endpoint,
                            (fun token -> HttpClientConnection.Attach(directory, Some endpoint.instance, token)),
                            timeout.Token
                        )
                with
                | :? HttpRequestException as failure ->
                    return
                        raise (
                            IOException(
                                sprintf
                                    "Cannot connect to the shared host for %s. Check that galatea serve is running with the same user and GALATEA_HOME. %s"
                                    directory
                                    failure.Message,
                                failure
                            )
                        )
                | :? OperationCanceledException when not cancellation.IsCancellationRequested ->
                    return
                        raise (
                            TimeoutException(
                                sprintf
                                    "The shared host for %s did not respond within 15 seconds. Check its terminal and host.log before reconnecting with galatea open."
                                    directory
                            )
                        )
        }
