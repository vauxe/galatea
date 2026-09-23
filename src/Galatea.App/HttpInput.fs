namespace Galatea.App

open System
open System.IO
open System.Net
open System.Text
open System.Security.Cryptography
open System.Collections.Concurrent
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Protocol

module internal HttpInput =
    let private maximumInput = 1_048_576

    let create (configuration: HttpInputConfiguration) maximumClients =
        let credentials =
            configuration.principals
            |> Map.toList
            |> List.map (fun (principal, variable) ->
                let token =
                    Environment.GetEnvironmentVariable variable
                    |> Option.ofObj
                    |> Option.defaultValue ""

                if String.IsNullOrWhiteSpace token || Utf8.byteCount token > 4096 then
                    invalidOp ("Missing or invalid HTTP token in " + variable + ".")

                { principal = principal
                  channel = "http"
                  origin = InputOrigin.Principal },
                SHA256.HashData(Utf8.encode token))

        let hashes = credentials |> List.map (snd >> Convert.ToHexString)

        if (Set.ofList hashes).Count <> hashes.Length then
            invalidOp "HTTP principals must have distinct tokens."

        let listener = new HttpListener()
        listener.Prefixes.Add configuration.listen
        let shutdown = new CancellationTokenSource()
        let clients = ConcurrentDictionary<Guid, InputSource * ClientOutput>()
        let active = ConcurrentDictionary<Guid, Task>()

        let authenticate (request: HttpListenerRequest) =
            let supplied =
                request.Headers["Authorization"] |> Option.ofObj |> Option.defaultValue ""

            if
                not (supplied.StartsWith("Bearer ", StringComparison.Ordinal))
                || supplied.Length > 4103
            then
                None
            else
                let digest = SHA256.HashData(Utf8.encode (supplied.Substring 7))

                credentials
                |> List.tryPick (fun (source, expected) ->
                    if CryptographicOperations.FixedTimeEquals(digest, expected) then
                        Some source
                    else
                        None)

        let write (context: HttpListenerContext) status notification cancellation =
            task {
                let encoded = Utf8.encode (Protocol.encode notification)

                let bytes =
                    if int64 encoded.Length <= ClientTransports.outputBytes then
                        encoded
                    else
                        let id =
                            match notification with
                            | Notification.Query(_, id, _)
                            | Notification.Accepted(id, _, _, _) -> Some id
                            | _ -> None

                        Protocol.encode (
                            Notification.Problem
                                { id = id
                                  text = "Response exceeds output limit; use bounded recall queries." }
                        )
                        |> Utf8.encode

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
            write context status (Notification.Problem { id = None; text = detail }) cancellation

        let handle (handleClient: ClientConnection -> Task<unit>) (context: HttpListenerContext) cancellation id =
            task {
                use timeout =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellation, shutdown.Token)

                timeout.CancelAfter(TimeSpan.FromSeconds 30.)

                try
                    context.Response.Headers["Cache-Control"] <- "no-store"

                    try
                        match authenticate context.Request with
                        | None ->
                            context.Response.Headers["WWW-Authenticate"] <- "Bearer"
                            do! problem context 401 "Authentication required." timeout.Token
                        | Some source ->
                            let path =
                                context.Request.Url
                                |> Option.ofObj
                                |> Option.map _.AbsolutePath
                                |> Option.defaultValue ""

                            match context.Request.HttpMethod, path with
                            | "POST", "/request" ->
                                if context.Request.ContentLength64 > int64 maximumInput then
                                    context.Response.KeepAlive <- false
                                    do! problem context 413 "Request exceeds input limit." timeout.Token
                                else
                                    timeout.CancelAfter(TimeSpan.FromSeconds 10.)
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
                                        let wire = ClientProtocol.encode request + "\n"
                                        use input = new MemoryStream(Utf8.encode wire)
                                        let mutable response = None

                                        do!
                                            handleClient
                                                { source = source
                                                  isOperator = false
                                                  input = input
                                                  send =
                                                    (fun notification ->
                                                        match notification with
                                                        | Notification.Accepted _
                                                        | Notification.Query _
                                                        | Notification.Problem _ -> response <- Some notification
                                                        | _ -> ())
                                                  cancellation = timeout.Token }

                                        match response with
                                        | Some value -> do! write context 200 value timeout.Token
                                        | None -> do! problem context 500 "Request produced no response." timeout.Token
                            | "GET", "/events" ->
                                context.Response.ContentType <- "application/x-ndjson; charset=utf-8"
                                context.Response.SendChunked <- true

                                use output =
                                    new StreamWriter(context.Response.OutputStream, UTF8Encoding(false), 4096, true)
                                // A blank line flushes headers even when there are no Sessions yet.
                                do! output.WriteLineAsync(ReadOnlyMemory<char>.Empty, timeout.Token)
                                do! output.FlushAsync timeout.Token

                                use writer =
                                    new ClientOutput(
                                        output,
                                        ClientTransports.outputBytes,
                                        (fun () -> timeout.Cancel()),
                                        timeout.Token
                                    )

                                clients[id] <- source, writer

                                do!
                                    handleClient
                                        { source = source
                                          isOperator = false
                                          input = Stream.Null
                                          send = writer.Send
                                          cancellation = writer.Cancellation }

                                try
                                    do! Task.Delay(TimeSpan.FromSeconds 25., writer.Cancellation)
                                with :? OperationCanceledException ->
                                    ()

                                clients.TryRemove id |> ignore
                                do! writer.Complete()
                            | _ -> do! problem context 404 "Use POST /request or GET /events." timeout.Token
                    with
                    | :? InvalidDataException ->
                        do! problem context 413 "Request exceeds input limit." CancellationToken.None
                    | :? DecoderFallbackException ->
                        do! problem context 400 "Request must be UTF-8." CancellationToken.None
                    | :? OperationCanceledException
                    | :? HttpListenerException
                    | :? IOException
                    | :? ObjectDisposedException -> ()
                finally
                    clients.TryRemove id |> ignore
                    context.Response.Close()
            }

        let complete () =
            task {
                shutdown.Cancel()
                listener.Stop()

                for _, writer in clients.Values do
                    writer.Disconnect()

                let tasks = active.Values |> Seq.toArray

                if tasks.Length > 0 then
                    do! Task.WhenAll tasks
            }

        { new ClientTransport with
            member _.Publish(source, notification) =
                for principal, writer in clients.Values do
                    if
                        source
                        |> Option.exists (fun value ->
                            value.principal = principal.principal && value.channel = principal.channel)
                    then
                        writer.Send notification

            member _.Run(handleClient, _, cancellation) =
                task {
                    listener.Start()

                    use linked =
                        CancellationTokenSource.CreateLinkedTokenSource(cancellation, shutdown.Token)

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

                                    if active.Count >= maximumClients then
                                        context.Response.StatusCode <- 503
                                        context.Response.Close()
                                    else
                                        let id = Guid.NewGuid()
                                        active[id] <- handle handleClient context linked.Token id

                                return None
                            with
                            | :? OperationCanceledException -> return None
                            | :? HttpListenerException when linked.IsCancellationRequested -> return None
                            | failure -> return Some failure
                        }

                    do! complete ()
                    failure |> Option.iter raise
                }

            member _.Complete() = complete ()

            member _.Dispose() =
                shutdown.Cancel()
                listener.Close()
                shutdown.Dispose() }

    let combine (local: ClientTransport) (remote: ClientTransport) =
        { new ClientTransport with
            member _.Publish(source, notification) =
                local.Publish(source, notification)
                remote.Publish(source, notification)

            member _.Run(handleClient, _, cancellation) =
                task {
                    use stop = CancellationTokenSource.CreateLinkedTokenSource cancellation
                    let first = local.Run(handleClient, None, stop.Token)
                    let second = remote.Run(handleClient, None, stop.Token)
                    let! _ = Task.WhenAny(first, second)
                    stop.Cancel()
                    let! _ = Task.WhenAll(first, second)
                    return ()
                }

            member _.Complete() =
                task {
                    do! local.Complete()
                    do! remote.Complete()
                }

            member _.Dispose() =
                local.Dispose()
                remote.Dispose() }
