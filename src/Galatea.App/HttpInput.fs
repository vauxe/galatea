namespace Galatea.App

open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Security.Cryptography
open System.Collections.Concurrent
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Protocol

module internal HttpInput =
    let private maximumInput = ClientLimits.maxObjectUtf8Bytes

    type private HttpTransport(directory: string, maximumClients: int, ready: unit -> unit) =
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
        let mutable published = false

        let authenticate (request: HttpListenerRequest) =
            let supplied =
                request.Headers["Authorization"] |> Option.ofObj |> Option.defaultValue ""

            supplied.StartsWith("Bearer ", StringComparison.Ordinal)
            && supplied.Length <= 4103
            && CryptographicOperations.FixedTimeEquals(
                ReadOnlySpan<byte>(SHA256.HashData(Utf8.encode (supplied.Substring 7))),
                ReadOnlySpan<byte>(credential)
            )

        let write (context: HttpListenerContext) status notification cancellation =
            task {
                let bytes = Utf8.encode (NotificationLine.encode notification)

                try
                    context.Response.StatusCode <- status
                    context.Response.ContentType <- "application/json; charset=utf-8"
                    context.Response.ContentLength64 <- int64 bytes.Length

                    do!
                        context.Response.OutputStream
                            .WriteAsync(bytes.AsMemory(), cancellation)
                            .AsTask()
                            .WaitAsync(TimeSpan.FromSeconds 10., shutdown.Token)
                with
                | :? OperationCanceledException
                | :? TimeoutException
                | :? HttpListenerException
                | :? IOException
                | :? ObjectDisposedException -> ()
            }

        let problem context status detail cancellation =
            write
                context
                status
                (Notification.Problem
                    { id = None
                      session = None
                      text = detail })
                cancellation

        let fail (handlers: ClientHandlers) failure =
            fatal.TrySetResult failure |> ignore
            handlers.failed failure
            shutdown.Cancel()

        // Handler failures are host faults, even when their type also describes transport I/O.
        let invoke handlers (cancellation: CancellationToken) action =
            try
                Some(action ())
            with
            | :? OperationCanceledException when cancellation.IsCancellationRequested -> None
            // boundary: Synchronous host callback faults escalate to fatal host shutdown instead of transport error.
            | failure ->
                fail handlers failure
                None

        // Requests can fault after yielding; these failures still belong to the host boundary,
        // including IOException and StoreFailure, rather than the HTTP connection's read/write path.
        let invokeRequest (handlers: ClientHandlers) request (cancellation: CancellationToken) =
            task {
                try
                    let! response = handlers.request request cancellation
                    return Some response
                with
                | :? OperationCanceledException when cancellation.IsCancellationRequested -> return None
                // boundary: Asynchronous host request faults escalate to fatal host shutdown instead of HTTP 500.
                | failure ->
                    fail handlers failure
                    return None
            }

        let handle (handlers: ClientHandlers) (context: HttpListenerContext) cancellation id isEvent =
            task {
                use timeout =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellation, shutdown.Token)

                try
                    context.Response.Headers["Cache-Control"] <- "no-store"

                    try
                        if not (authenticate context.Request) then
                            context.Response.Headers["WWW-Authenticate"] <- "Bearer"
                            do! problem context 401 "Authentication required." timeout.Token
                        else
                            let path =
                                context.Request.Url
                                |> Option.ofObj
                                |> Option.map _.AbsolutePath
                                |> Option.defaultValue ""

                            match context.Request.HttpMethod, path with
                            | "POST", "/request" ->
                                timeout.CancelAfter(TimeSpan.FromSeconds 10.)

                                if context.Request.ContentLength64 > int64 maximumInput then
                                    context.Response.KeepAlive <- false
                                    do! problem context 413 "Request exceeds input limit." timeout.Token
                                else
                                    use captured = new MemoryStream()
                                    let buffer = Array.zeroCreate<byte> 8192
                                    let mutable reading = true

                                    while reading do
                                        let! count =
                                            context.Request.InputStream.ReadAsync(buffer.AsMemory(), timeout.Token)

                                        if count = 0 then
                                            reading <- false
                                        elif captured.Length + int64 count > int64 maximumInput then
                                            raise (InvalidDataException "Request exceeds input limit.")
                                        else
                                            captured.Write(buffer, 0, count)

                                    let raw = Utf8.decode (captured.ToArray())

                                    match Protocol.decode maximumInput raw with
                                    | Error error -> do! write context 400 (Notification.Problem error) timeout.Token
                                    | Ok request ->
                                        timeout.Token.ThrowIfCancellationRequested()

                                        match! invokeRequest handlers request timeout.Token with
                                        | Some response -> do! write context 200 response timeout.Token
                                        | None -> ()
                            | "GET", "/events" ->
                                context.Response.ContentType <- "application/x-ndjson; charset=utf-8"
                                context.Response.SendChunked <- true

                                use output =
                                    new StreamWriter(context.Response.OutputStream, UTF8Encoding(false), 4096, true)

                                use writer =
                                    new ClientOutput(
                                        output,
                                        ClientTransports.outputBytes,
                                        (fun () -> timeout.Cancel()),
                                        timeout.Token
                                    )

                                lock publicationGate (fun () ->
                                    clients[id] <- writer

                                    invoke handlers timeout.Token handlers.snapshots
                                    |> Option.iter (List.iter (NotificationLine.encode >> writer.Send))
                                    // Flush headers even when the initial Session set is empty.
                                    writer.Heartbeat())

                                try
                                    while not writer.Cancellation.IsCancellationRequested do
                                        do! Task.Delay(TimeSpan.FromSeconds 1., writer.Cancellation)
                                        writer.Heartbeat()
                                with :? OperationCanceledException ->
                                    ()

                                lock publicationGate (fun () -> clients.TryRemove id |> ignore)
                                do! writer.Complete()
                            | _ -> do! problem context 404 "Use POST /request or GET /events." timeout.Token
                    with
                    | :? InvalidDataException ->
                        do! problem context 413 "Request exceeds input limit." CancellationToken.None
                    | :? DecoderFallbackException ->
                        do! problem context 400 "Request must be UTF-8." CancellationToken.None
                    | :? OperationCanceledException when timeout.IsCancellationRequested -> ()
                    | :? HttpListenerException
                    | :? IOException
                    | :? ObjectDisposedException -> ()
                    // boundary: Per-connection worker escalates unexpected non-transport exceptions to host shutdown.
                    | failure -> fail handlers failure
                finally
                    lock publicationGate (fun () -> clients.TryRemove id |> ignore)

                    lock admissionGate (fun () ->
                        if isEvent then
                            streams <- streams - 1
                        else
                            requests <- requests - 1)

                    context.Response.Close()
            }

        let complete () =
            task {
                lock admissionGate (fun () -> closing <- true)
                shutdown.Cancel()
                listener.Stop()

                lock publicationGate (fun () ->
                    for writer in clients.Values do
                        writer.Disconnect())

                let tasks = active.Values |> Seq.toArray

                if tasks.Length > 0 then
                    do! Task.WhenAll tasks

                if published then
                    BackendDiscovery.remove directory instance
                    published <- false
            }

        interface ClientTransport with
            member _.Instance = instance
            member _.Mode = HostMode.Shared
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

                    let publication =
                        BackendDiscovery.publish
                            directory
                            { instance = instance
                              endpoint = endpoint
                              accessKey = accessKey }

                    match publication with
                    | Error detail -> return Error detail
                    | Ok() ->
                        published <- true
                        ready ()
                        use _stop = linked.Token.Register(fun () -> listener.Stop())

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
                                            context.Response.StatusCode <- 503
                                            context.Response.Close()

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

                if published then
                    BackendDiscovery.remove directory instance

                shutdown.Dispose()

    let create directory maximumClients ready =
        new HttpTransport(directory, maximumClients, ready) :> ClientTransport
