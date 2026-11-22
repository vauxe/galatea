namespace Galatea.App.Transport

open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Security.Cryptography
open System.Collections.Concurrent
open System.Threading
open System.Threading.Tasks
open Galatea.Protocol
open Galatea.App.Common

module internal HttpInput =
    let private maximumInput = ClientLimits.maxObjectUtf8Bytes

    type HttpTransport(directory: string, maximumClients: int, readTimeout: TimeSpan, ready: unit -> unit) =
        let instance = Guid.NewGuid().ToString("N")
        let accessKey = Convert.ToHexString(RandomNumberGenerator.GetBytes 32)
        let credential = SHA256.HashData(Utf8.encode accessKey)
        let publicationGate = obj ()
        let admissionGate = obj ()
        let listener = new HttpListener()
        let shutdown = new CancellationTokenSource()
        let clients = ConcurrentDictionary<Guid, ClientOutput>()
        let active = ConcurrentDictionary<Guid, Task>()

        let fatal =
            TaskCompletionSource<exn>(TaskCreationOptions.RunContinuationsAsynchronously)

        let mutable requests = 0
        let mutable streams = 0
        let mutable closing = false
        let mutable publication: IDisposable option = None

        let authenticate (request: HttpListenerRequest) =
            let supplied =
                request.Headers["Authorization"] |> Option.ofObj |> Option.defaultValue ""

            supplied.StartsWith("Bearer ", StringComparison.Ordinal)
            && supplied.Length <= 4103
            && CryptographicOperations.FixedTimeEquals(
                ReadOnlySpan<byte>(SHA256.HashData(Utf8.encode (supplied.Substring 7))),
                ReadOnlySpan<byte>(credential)
            )

        /// Writes one response, even after the request was cancelled, because a response closed
        /// without a body reaches the client as an empty success. False means the client did not receive it.
        let write (context: HttpListenerContext) status notification =
            task {
                let bytes = Utf8.encode (NotificationLine.encode notification)

                try
                    context.Response.StatusCode <- status
                    context.Response.ContentType <- "application/json; charset=utf-8"
                    context.Response.ContentLength64 <- int64 bytes.Length

                    do!
                        context.Response.OutputStream
                            .WriteAsync(bytes.AsMemory())
                            .AsTask()
                            .WaitAsync(TimeSpan.FromSeconds 10.)

                    return true
                with
                | :? TimeoutException
                | :? HttpListenerException
                | :? IOException
                | :? ObjectDisposedException -> return false
            }

        let finishResponse action =
            try
                action ()
            with
            | :? HttpListenerException
            | :? IOException
            | :? ObjectDisposedException -> ()

        let problem code id text =
            Notification.Problem
                { id = id
                  session = None
                  code = code
                  text = text }

        let fail (handlers: ClientHandlers) failure =
            fatal.TrySetResult failure |> ignore
            handlers.failed failure
            shutdown.Cancel()

        /// Only storage faults stop the shared host; another fault ends this connection alone.
        let fault handlers (failure: exn) =
            match failure with
            | :? Microsoft.Data.Sqlite.SqliteException -> fail handlers failure
            | _ -> ()

        let readBody (context: HttpListenerContext) (cancellation: CancellationToken) =
            task {
                use captured = new MemoryStream()
                let buffer = Array.zeroCreate<byte> 8192
                let mutable reading = true

                while reading do
                    let! count = context.Request.InputStream.ReadAsync(buffer.AsMemory(), cancellation)

                    if count = 0 then
                        reading <- false
                    elif captured.Length + int64 count > int64 maximumInput then
                        raise (InvalidDataException "Request exceeds input limit.")
                    else
                        captured.Write(buffer, 0, count)

                return Utf8.decode (captured.ToArray())
            }

        let handle (handlers: ClientHandlers) (context: HttpListenerContext) cancellation id isEvent =
            task {
                use connection =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellation, shutdown.Token)

                // Every request path answers; a connection whose answer could not be written is aborted.
                let answered = ref false

                let answer status notification =
                    task {
                        let! sent = write context status notification
                        answered.Value <- sent
                    }

                try
                    context.Response.Headers["Cache-Control"] <- "no-store"

                    try
                        if not (authenticate context.Request) then
                            context.Response.Headers["WWW-Authenticate"] <- "Bearer"
                            do! answer 401 (problem ProblemCode.InvalidRequest None "Authentication required.")
                        else
                            let path =
                                context.Request.Url
                                |> Option.ofObj
                                |> Option.map _.AbsolutePath
                                |> Option.defaultValue ""

                            match context.Request.HttpMethod, path with
                            | "POST", "/request" ->
                                if context.Request.ContentLength64 > int64 maximumInput then
                                    context.Response.KeepAlive <- false
                                    do! answer 413 (problem ProblemCode.TooLarge None "Request exceeds input limit.")
                                else
                                    // Only the body read has a deadline; the handler runs until it answers or the host stops.
                                    use reading = CancellationTokenSource.CreateLinkedTokenSource connection.Token
                                    reading.CancelAfter readTimeout
                                    let! raw = readBody context reading.Token

                                    match Protocol.decode maximumInput raw with
                                    | Error error -> do! answer 400 (Notification.Problem error)
                                    | Ok request ->
                                        let requestId = Some(Request.id request)

                                        try
                                            let! response = handlers.request request connection.Token
                                            do! answer 200 response
                                        with
                                        | :? OperationCanceledException when connection.IsCancellationRequested ->
                                            do!
                                                answer
                                                    503
                                                    (problem
                                                        ProblemCode.Unavailable
                                                        requestId
                                                        "The host stopped before answering the request.")
                                        // boundary: ClientHandlers.respond answers handler faults; an escaping storage failure stops the host.
                                        | failure ->
                                            fault handlers failure

                                            do!
                                                answer
                                                    500
                                                    (problem
                                                        ProblemCode.Internal
                                                        requestId
                                                        ("The host could not complete the request: " + failure.Message))
                            | "GET", "/events" ->
                                context.Response.ContentType <- "application/x-ndjson; charset=utf-8"
                                context.Response.SendChunked <- true

                                use output =
                                    new StreamWriter(context.Response.OutputStream, UTF8Encoding(false), 4096, true)

                                use writer =
                                    new ClientOutput(
                                        output,
                                        ClientTransports.outputBytes,
                                        (fun () -> connection.Cancel()),
                                        connection.Token
                                    )

                                lock publicationGate (fun () ->
                                    clients[id] <- writer

                                    try
                                        handlers.snapshots () |> List.iter (NotificationLine.encode >> writer.Send)
                                        // Flush headers even when the initial Session set is empty.
                                        writer.Heartbeat()
                                    // boundary: A snapshot fault closes this stream; a storage failure also stops the host.
                                    with failure ->
                                        fault handlers failure
                                        writer.Disconnect())

                                try
                                    while not writer.Cancellation.IsCancellationRequested do
                                        do! Task.Delay(TimeSpan.FromSeconds 1., writer.Cancellation)
                                        writer.Heartbeat()
                                with :? OperationCanceledException ->
                                    ()

                                lock publicationGate (fun () -> clients.TryRemove id |> ignore)
                                do! writer.Complete()
                            | _ ->
                                do!
                                    answer
                                        404
                                        (problem ProblemCode.InvalidRequest None "Use POST /request or GET /events.")
                    with
                    | :? InvalidDataException ->
                        do! answer 413 (problem ProblemCode.TooLarge None "Request exceeds input limit.")
                    | :? DecoderFallbackException ->
                        do! answer 400 (problem ProblemCode.InvalidRequest None "Request must be UTF-8.")
                    | :? OperationCanceledException when isEvent -> ()
                    | :? OperationCanceledException when connection.IsCancellationRequested ->
                        do!
                            answer
                                503
                                (problem ProblemCode.Unavailable None "The host stopped before reading the request.")
                    | :? OperationCanceledException ->
                        do!
                            answer
                                408
                                (problem ProblemCode.Unavailable None "The request body was not received in time.")
                    | :? HttpListenerException
                    | :? IOException
                    | :? ObjectDisposedException -> ()
                    // boundary: An unexpected connection fault ends this connection; a storage failure also stops the host.
                    | failure -> fault handlers failure
                finally
                    lock publicationGate (fun () -> clients.TryRemove id |> ignore)

                    lock admissionGate (fun () ->
                        if isEvent then
                            streams <- streams - 1
                        else
                            requests <- requests - 1)

                    finishResponse (fun () ->
                        if isEvent || answered.Value then
                            context.Response.Close()
                        else
                            context.Response.Abort())
            }

        let complete () =
            task {
                lock admissionGate (fun () -> closing <- true)
                shutdown.Cancel()

                lock publicationGate (fun () ->
                    for writer in clients.Values do
                        writer.Disconnect())

                let tasks = active.Values |> Seq.toArray

                if tasks.Length > 0 then
                    do! Task.WhenAll tasks

                // Stopping the listener closes open responses as empty successes, so it waits for every answer.
                listener.Stop()

                publication |> Option.iter _.Dispose()
                publication <- None
            }

        interface ClientTransport with
            member _.Instance = instance
            member _.Mode = HostMode.Shared
            member _.Clients = lock admissionGate (fun () -> streams)
            member _.PublicationGate = publicationGate

            // The gate orders snapshots and events; encoding happens once, before it.
            member _.Publish notification =
                let line = NotificationLine.encode notification

                lock publicationGate (fun () ->
                    for writer in clients.Values do
                        writer.Send line)

            member _.Run(handlers, cancellation) =
                task {
                    use linked =
                        CancellationTokenSource.CreateLinkedTokenSource(cancellation, shutdown.Token)

                    let mutable endpoint = ""
                    let mutable listening = false
                    let mutable observations = 0

                    while not listening do
                        linked.Token.ThrowIfCancellationRequested()
                        use probe = new TcpListener(IPAddress.Loopback, 0)
                        probe.Start()
                        let port = (probe.LocalEndpoint :?> IPEndPoint).Port
                        probe.Stop()
                        endpoint <- sprintf "http://127.0.0.1:%d/" port
                        listener.Prefixes.Clear()
                        listener.Prefixes.Add endpoint

                        try
                            listener.Start()
                            listening <- true
                        with :? HttpListenerException when observations < 9 ->
                            observations <- observations + 1

                    let published =
                        BackendDiscovery.publish
                            directory
                            (HostRecord.Shared
                                { instance = instance
                                  endpoint = endpoint
                                  accessKey = accessKey })

                    match published with
                    | Error detail -> return Error detail
                    | Ok record ->
                        publication <- Some(record :> IDisposable)
                        ready ()

                        let! failure =
                            task {
                                try
                                    while not linked.IsCancellationRequested do
                                        let! context = listener.GetContextAsync().WaitAsync(linked.Token)

                                        for pair in active.ToArray() do
                                            if pair.Value.IsCompleted then
                                                active.TryRemove pair.Key |> ignore
                                                do! pair.Value

                                        let isEvent =
                                            context.Request.HttpMethod = "GET"
                                            && (context.Request.Url
                                                |> Option.ofObj
                                                |> Option.exists (fun url -> url.AbsolutePath = "/events"))

                                        let admitted =
                                            lock admissionGate (fun () ->
                                                if
                                                    closing
                                                    || (if isEvent then streams else requests) >= maximumClients
                                                then
                                                    false
                                                else
                                                    if isEvent then
                                                        streams <- streams + 1
                                                    else
                                                        requests <- requests + 1

                                                    true)

                                        if admitted then
                                            let id = Guid.NewGuid()

                                            active[id] <-
                                                Task.Run(
                                                    Func<Task>(fun () ->
                                                        handle handlers context linked.Token id isEvent :> Task)
                                                )
                                        else
                                            finishResponse (fun () ->
                                                context.Response.StatusCode <- 503
                                                context.Response.Close())

                                    return None
                                with
                                | :? OperationCanceledException -> return None
                                | :? HttpListenerException when linked.IsCancellationRequested -> return None
                                // boundary: Listener accept loop captures unexpected failure so complete () runs before returning.
                                | failure -> return Some failure
                            }

                        linked.Cancel()
                        do! complete ()

                        if fatal.Task.IsCompletedSuccessfully then
                            raise fatal.Task.Result

                        failure |> Option.iter raise
                        return Ok()
                }

            member _.Complete() = complete ()

        interface IDisposable with
            member _.Dispose() =
                shutdown.Cancel()
                listener.Close()
                publication |> Option.iter _.Dispose()
                publication <- None

                shutdown.Dispose()

    /// Bounds each request body read; handlers are bounded only by host cancellation.
    let create directory maximumClients ready =
        new HttpTransport(directory, maximumClients, TimeSpan.FromSeconds 10., ready) :> ClientTransport
