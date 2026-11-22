namespace Galatea.App.Providers

open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Http
open System.Net.WebSockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Agent
open Galatea.App.Common

/// What the stream consumer wants after one event.
[<RequireQualifiedAccess>]
type internal Next =
    | Continue
    | Stop
    | Fail of Fault

module internal TransportFailure =
    /// Failed I/O while exchanging a provider request, as a failure. Other exceptions are bugs and stay exceptions.
    let (|Recognized|_|) (error: exn) =
        match error with
        | :? InvalidDataException -> Some(Fault.malformed error.Message)
        | :? HttpRequestException
        | :? IOException
        | :? WebSocketException
        | :? TimeoutException
        | :? OperationCanceledException ->
            Some(Fault.create ProviderErrorKind.Unavailable ("Provider transport failed: " + error.Message))
        | _ -> None

/// HTTP streaming for every dialect. Each SSE payload is parsed once and passed to the consumer.
module internal ProviderHttpStream =
    /// Error bodies are diagnostics; they share the per-event bound and a failed read leaves them empty.
    let private failureDetails maxBytes (content: HttpContent) cancellation =
        task {
            try
                return! HttpBody.readUtf8 maxBytes content cancellation
            with
            | :? OperationCanceledException when cancellation.IsCancellationRequested ->
                return raise (OperationCanceledException cancellation)
            | :? HttpRequestException
            | :? IOException
            | :? InvalidDataException
            | :? TaskCanceledException -> return ""
        }

    let private send (model: RequestModel) (url: string) (headers: (string * string) list) (body: string) cancellation =
        task {
            let content = new ByteArrayContent(Encoding.UTF8.GetBytes body)
            content.Headers.ContentType <- Headers.MediaTypeHeaderValue("application/json", "utf-8")
            use request = new HttpRequestMessage(HttpMethod.Post, url, Content = content)

            for name, value in ("Accept", "text/event-stream") :: headers do
                let valid = value |> Seq.forall (fun c -> c >= ' ' && c <= '~')

                if
                    String.IsNullOrWhiteSpace name
                    || not valid
                    || not (request.Headers.TryAddWithoutValidation(name, value))
                then
                    invalidOp $"provider authorization produced an invalid HTTP header '%s{name}'"

            let! response =
                ProviderClient.http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)

            if response.IsSuccessStatusCode then
                return Ok response
            else
                use failed = response
                let! details = failureDetails model.maxEventBytes failed.Content cancellation
                return Error(ProviderErrors.statusFailure (RequestModel.kind model) failed details |> fst)
        }

    /// Posts `body` and passes each parsed event to `onEvent` until it stops or the stream ends.
    let read
        (model: RequestModel)
        (url: string)
        (headers: (string * string) list)
        (body: string)
        (onEvent: JsonElement -> Next)
        (cancellation: CancellationToken)
        : Task<Result<unit, Fault>> =
        task {
            let mutable submitted = false

            try
                match! send model url headers body cancellation with
                | Error failure -> return Error failure
                | Ok response ->
                    submitted <- true
                    use response = response

                    let withHeaders =
                        ProviderErrors.withStreamHeaders (RequestModel.kind model) response.Headers
                    // Owned by this read: the first failure reported by the consumer or the parser.
                    let failure = ref None

                    let onData raw =
                        raw <> "[DONE]"
                        && match Json.parse raw |> Result.map onEvent with
                           | Ok Next.Continue -> true
                           | Ok Next.Stop -> false
                           | Ok(Next.Fail reason)
                           | Error reason ->
                               failure.Value <- Some(withHeaders reason)
                               false

                    match response.Content.Headers.ContentType |> Option.ofObj with
                    | Some contentType when contentType.MediaType = "application/json" ->
                        let! complete = HttpBody.readUtf8 model.maxResponseBytes response.Content cancellation
                        onData complete |> ignore
                    | _ ->
                        do!
                            HttpBody.readSseEvents
                                model.maxEventBytes
                                model.maxResponseBytes
                                response.Content
                                onData
                                cancellation

                    return
                        match failure.Value with
                        | Some reason -> Error reason
                        | None -> Ok()
            with
            | :? OperationCanceledException when cancellation.IsCancellationRequested ->
                return raise (OperationCanceledException cancellation)
            | TransportFailure.Recognized reason when submitted -> return Error { reason with submitted = true }
        }

/// How one request used its WebSocket, for the Session's fallback decision.
[<RequireQualifiedAccess>]
type internal SocketOutcome =
    | Completed
    | Transient
    | UpgradeRejected
    | NotUsed

/// Consecutive transient WebSocket failures select HTTP for the Session; a completed response resets the count.
module internal Fallback =
    let failureLimit = 3

    let next (failures: int) =
        function
        | SocketOutcome.Completed -> 0
        | SocketOutcome.Transient -> failures + 1
        | SocketOutcome.UpgradeRejected -> failureLimit
        | SocketOutcome.NotUsed -> failures

    let httpOnly failures = failures >= failureLimit

/// Responses WebSocket transport with a bounded fallback to HTTP streaming.
module internal ResponsesSocket =
    type private Baseline =
        { responseId: string
          propertiesDigest: string
          itemDigests: string array }

    let private incremental propertiesDigest (current: string array) (previous: Baseline) =
        if
            previous.propertiesDigest = propertiesDigest
            && current.Length >= previous.itemDigests.Length
            && current.AsSpan(0, previous.itemDigests.Length).SequenceEqual(previous.itemDigests.AsSpan())
        then
            Some(previous.responseId, previous.itemDigests.Length)
        else
            None

    [<RequireQualifiedAccess>]
    type Ending =
        | Finished
        /// The server lost the continuation or connection slot before output; one full retry follows.
        | RetryFull

    /// The server asks for a full retry with these codes when no output was produced.
    let private recoverable (event: JsonElement) =
        Json.peekText "type" event = Some "error"
        && match ProviderErrors.errorCode event with
           | Some("previous_response_not_found" | "websocket_connection_limit_reached") -> true
           | _ -> false

    let private readEvent (message: MemoryStream) =
        try
            Utf8.decodeSpan (ReadOnlySpan(message.GetBuffer(), 0, int message.Length))
            |> Json.parse
        with :? DecoderFallbackException ->
            Error(Fault.malformed "Responses returned invalid UTF-8.")

    /// Reads messages until the consumer stops. Each message and the whole response are bounded.
    let readMessages (model: RequestModel) canRecover onEvent (socket: WebSocket) cancellation =
        task {
            use message = new MemoryStream()
            let buffer = Array.zeroCreate<byte> 8192
            let mutable total = 0L
            let mutable emptyFragments = 0
            let mutable outputObserved = false
            let mutable ending = None

            while ending.IsNone do
                let! frame = socket.ReceiveAsync(buffer.AsMemory(), cancellation)

                if frame.MessageType = WebSocketMessageType.Close then
                    raise (IOException "Responses socket closed before the response finished.")

                total <- total + int64 frame.Count

                emptyFragments <-
                    if frame.Count = 0 && not frame.EndOfMessage then
                        emptyFragments + 1
                    else
                        0

                if frame.MessageType <> WebSocketMessageType.Text then
                    ending <- Some(Error(Fault.malformed "Unexpected binary provider frame."))
                elif emptyFragments > 1024 then
                    ending <- Some(Error(Fault.malformed "Too many consecutive empty Responses fragments."))
                elif message.Length + int64 frame.Count > int64 model.maxEventBytes then
                    ending <- Some(Error(Fault.malformed $"A Responses message exceeds %d{model.maxEventBytes} bytes."))
                elif total > int64 model.maxResponseBytes then
                    ending <-
                        Some(Error(Fault.malformed $"The Responses payload exceeds %d{model.maxResponseBytes} bytes."))
                else
                    message.Write(buffer, 0, frame.Count)

                    if frame.EndOfMessage then
                        let event = readEvent message
                        message.SetLength 0L

                        match event with
                        | Error failure -> ending <- Some(Error failure)
                        | Ok event when canRecover && not outputObserved && recoverable event ->
                            ending <- Some(Ok Ending.RetryFull)
                        | Ok event ->
                            match onEvent event with
                            | Next.Continue -> outputObserved <- outputObserved || Failures.generated event
                            | Next.Stop -> ending <- Some(Ok Ending.Finished)
                            | Next.Fail failure -> ending <- Some(Error failure)

            return ending.Value
        }

    [<RequireQualifiedAccess>]
    type private Connected =
        | Open
        | Rejected
        | Refused of Fault

    /// A leased connection has one reader and one writer. A completed response is its only continuation baseline.
    type private Connection(createSocket: unit -> ClientWebSocket) =
        let gate = obj ()
        let mutable socket: ClientWebSocket option = None
        let mutable disposed = false
        let mutable headers: (string * string) list = []
        let mutable previous: Baseline option = None

        let reset () =
            previous <- None

            socket
            |> Option.iter (fun value ->
                value.Abort()
                value.Dispose())

            socket <- None

        let current (requestHeaders: (string * string) list) =
            lock gate (fun () ->
                ObjectDisposedException.ThrowIf(disposed, typeof<Connection>)

                match socket with
                | Some value when value.State = WebSocketState.Open -> value, true
                | _ ->
                    reset ()
                    let value = createSocket ()
                    value.Options.CollectHttpResponseDetails <- true

                    for name, valueText in requestHeaders do
                        value.Options.SetRequestHeader(name, valueText)

                    socket <- Some value
                    value, false)

        let connect existing (endpoint: string) (value: ClientWebSocket) (cancellation: CancellationToken) =
            task {
                if existing then
                    return Connected.Open
                else
                    let builder = UriBuilder endpoint
                    builder.Scheme <- if builder.Scheme = "https" then "wss" else "ws"

                    try
                        do! value.ConnectAsync(builder.Uri, ProviderClient.http, cancellation)
                        return Connected.Open
                    with :? WebSocketException as failure ->
                        match value.HttpStatusCode with
                        | HttpStatusCode.UpgradeRequired
                        | HttpStatusCode.NotFound
                        | HttpStatusCode.MethodNotAllowed -> return Connected.Rejected
                        | code when int code >= 300 ->
                            use response = new HttpResponseMessage(code)

                            match value.HttpResponseHeaders with
                            | null -> ()
                            | responseHeaders ->
                                for header in responseHeaders do
                                    response.Headers.TryAddWithoutValidation(header.Key, header.Value) |> ignore

                            return
                                Connected.Refused(
                                    ProviderErrors.statusFailure ProviderKind.Responses response "" |> fst
                                )
                        | _ -> return raise failure
            }

        let rec attempt
            (model: RequestModel)
            (requestHeaders: (string * string) list)
            (request: ResponsesDialect.Request)
            (onEvent: JsonElement -> Next)
            (completed: unit -> ResponsesDialect.Continuation option)
            (cancellation: CancellationToken)
            canRecover
            : Task<Result<unit, Fault> * SocketOutcome> =
            task {
                let mutable submitted = false
                let mutable reused = false

                try
                    let endpoint = RequestModel.endpoint model "/responses"
                    let value, existing = current requestHeaders
                    reused <- existing

                    match! connect existing endpoint value cancellation with
                    | Connected.Rejected ->
                        lock gate reset

                        let! result =
                            ProviderHttpStream.read
                                model
                                endpoint
                                requestHeaders
                                (ResponsesDialect.httpBody request)
                                onEvent
                                cancellation

                        return result, SocketOutcome.UpgradeRejected
                    | Connected.Refused failure ->
                        lock gate reset
                        return Error failure, SocketOutcome.NotUsed
                    | Connected.Open ->
                        let prior =
                            lock gate (fun () ->
                                ObjectDisposedException.ThrowIf(disposed, typeof<Connection>)
                                let baseline = previous
                                previous <- None
                                baseline)

                        let propertiesDigest = (Digest.items [| request.properties |])[0]
                        let inputDigests = Digest.items request.input
                        let delta = prior |> Option.bind (incremental propertiesDigest inputDigests)
                        let bytes = ResponsesDialect.socketBody request delta

                        if value.State <> WebSocketState.Open then
                            raise (IOException "Responses socket closed before sending the request.")

                        cancellation.ThrowIfCancellationRequested()
                        // A failed write cannot prove the peer did not receive the request.
                        submitted <- true
                        do! value.SendAsync(bytes, WebSocketMessageType.Text, true, cancellation)

                        match! readMessages model canRecover onEvent value cancellation with
                        | Ok Ending.RetryFull ->
                            lock gate reset
                            return! attempt model requestHeaders request onEvent completed cancellation false
                        | Ok Ending.Finished ->
                            cancellation.ThrowIfCancellationRequested()

                            let baseline =
                                completed ()
                                |> Option.map (fun (id, outputDigests) ->
                                    { responseId = id
                                      propertiesDigest = propertiesDigest
                                      itemDigests = Array.append inputDigests outputDigests })

                            lock gate (fun () ->
                                if not disposed then
                                    previous <- baseline)

                            return Ok(), SocketOutcome.Completed
                        | Error failure ->
                            lock gate reset
                            return Error failure, SocketOutcome.NotUsed
                with
                | :? WebSocketException
                | :? IOException as failure ->
                    lock gate reset

                    if canRecover && reused && not submitted then
                        cancellation.ThrowIfCancellationRequested()
                        return! attempt model requestHeaders request onEvent completed cancellation false
                    else
                        let fault =
                            Fault.create ProviderErrorKind.Unavailable ("Provider transport failed: " + failure.Message)

                        return Error { fault with submitted = submitted }, SocketOutcome.Transient
                | failure ->
                    lock gate reset
                    return raise failure
            }

        member _.Read
            (model: RequestModel)
            (requestHeaders: (string * string) list)
            (httpOnly: bool)
            (request: ResponsesDialect.Request)
            (onEvent: JsonElement -> Next)
            (completed: unit -> ResponsesDialect.Continuation option)
            (cancellation: CancellationToken)
            : Task<Result<unit, Fault> * SocketOutcome> =
            task {
                cancellation.ThrowIfCancellationRequested()

                lock gate (fun () ->
                    ObjectDisposedException.ThrowIf(disposed, typeof<Connection>)

                    if headers <> requestHeaders then
                        reset ()
                        headers <- requestHeaders)

                if httpOnly then
                    let endpoint = RequestModel.endpoint model "/responses"

                    let! result =
                        ProviderHttpStream.read
                            model
                            endpoint
                            requestHeaders
                            (ResponsesDialect.httpBody request)
                            onEvent
                            cancellation

                    return result, SocketOutcome.NotUsed
                else
                    return! attempt model requestHeaders request onEvent completed cancellation true
            }

        interface IDisposable with
            member _.Dispose() =
                lock gate (fun () ->
                    disposed <- true
                    reset ())

    type private Key = string * ProviderAuth * string

    /// Owns idle connections and per-Session fallback counts. Idle connections are bounded and evicted
    /// least recently used first. Concurrent leases never share a socket.
    type Pool(maximumIdle: int, ?createSocket: unit -> ClientWebSocket) =
        let createSocket = defaultArg createSocket (fun () -> new ClientWebSocket())
        let clock = TimeProvider.System
        let idleLimit = TimeSpan.FromSeconds 90.
        let gate = obj ()
        let idle = LinkedList<Key * Connection * int64>()
        let fallback = Dictionary<Key, (string * string) list * int>()
        // Incremented when a Session ends, so a lease taken before cannot return its connection or decision.
        let generations = Dictionary<string, int>()
        let active = HashSet<Connection>()
        let mutable disposed = false

        let removeIdle predicate =
            for (_, connection, _) as entry in idle |> Seq.filter predicate |> Seq.toArray do
                idle.Remove entry |> ignore
                (connection :> IDisposable).Dispose()

        let pruneExpired () =
            let now = clock.GetTimestamp()

            while idle.First
                  |> Option.ofObj
                  |> Option.exists (fun node ->
                      let _, _, since = node.Value
                      clock.GetElapsedTime(since, now) >= idleLimit) do
                let _, oldest, _ = (nonNull idle.First).Value
                idle.RemoveFirst()
                (oldest :> IDisposable).Dispose()

        do
            if maximumIdle < 0 then
                invalidArg (nameof maximumIdle) "Idle connection capacity must not be negative."

        let sweepInterval = TimeSpan.FromSeconds 15.

        let sweep =
            clock.CreateTimer(
                (fun _ ->
                    lock gate (fun () ->
                        if not disposed then
                            pruneExpired ())),
                null,
                sweepInterval,
                sweepInterval
            )

        let generation (session: string) =
            match generations.TryGetValue session with
            | true, value -> value
            | _ -> 0

        let lease (key: Key) headers (cancellation: CancellationToken) =
            lock gate (fun () ->
                cancellation.ThrowIfCancellationRequested()
                ObjectDisposedException.ThrowIf(disposed, typeof<Pool>)
                pruneExpired ()
                let _, _, session = key

                let failures =
                    match fallback.TryGetValue key with
                    | true, (known, failures) when known = headers -> failures
                    | _ -> 0

                let connection =
                    match idle |> Seq.tryFind (fun (owner, _, _) -> owner = key) with
                    | Some((_, connection, _) as entry) ->
                        idle.Remove entry |> ignore
                        connection
                    | None -> new Connection(createSocket)

                active.Add connection |> ignore
                connection, failures, generation session)

        let release (key: Key) headers (connection: Connection) failures leased outcome =
            lock gate (fun () ->
                active.Remove connection |> ignore
                let _, _, session = key
                let retained = not disposed && maximumIdle > 0 && generation session = leased

                if retained then
                    fallback[key] <- (headers, Fallback.next failures outcome)

                if not retained then
                    (connection :> IDisposable).Dispose()
                else
                    removeIdle (fun (owner, _, _) -> owner = key)
                    idle.AddLast((key, connection, clock.GetTimestamp())) |> ignore

                    while idle.Count > maximumIdle do
                        let _, oldest, _ = (nonNull idle.First).Value
                        idle.RemoveFirst()
                        (oldest :> IDisposable).Dispose())

        member _.ForgetSession(session: string) =
            lock gate (fun () ->
                generations[session] <- generation session + 1

                for key in
                    fallback.Keys
                    |> Seq.filter (fun (_, _, owner) -> owner = session)
                    |> Seq.toArray do
                    fallback.Remove key |> ignore

                removeIdle (fun ((_, _, owner), _, _) -> owner = session))

        /// Streams one Responses request. Only API-key Responses uses WebSocket; other kinds use HTTP directly.
        member _.Read
            (
                model: RequestModel,
                session: string,
                headers: (string * string) list,
                request: ResponsesDialect.Request,
                onEvent: JsonElement -> Next,
                completed: unit -> ResponsesDialect.Continuation option,
                cancellation: CancellationToken
            ) : Task<Result<unit, Fault>> =
            task {
                cancellation.ThrowIfCancellationRequested()

                if model.configuration.kind <> ProviderKind.Responses then
                    lock gate (fun () -> ObjectDisposedException.ThrowIf(disposed, typeof<Pool>))

                    return!
                        ProviderHttpStream.read
                            model
                            (RequestModel.endpoint model "/responses")
                            headers
                            (ResponsesDialect.httpBody request)
                            onEvent
                            cancellation
                else
                    let key: Key = model.configuration.baseUrl, model.configuration.auth, session

                    let connection, failures, leased = lease key headers cancellation
                    let mutable outcome = SocketOutcome.NotUsed

                    try
                        let! result, used =
                            connection.Read
                                model
                                headers
                                (Fallback.httpOnly failures)
                                request
                                onEvent
                                completed
                                cancellation

                        outcome <- used
                        return result
                    finally
                        release key headers connection failures leased outcome
            }

        interface IDisposable with
            member _.Dispose() =
                lock gate (fun () ->
                    disposed <- true

                    sweep.Dispose()

                    for _, connection, _ in idle do
                        (connection :> IDisposable).Dispose()

                    for connection in active do
                        (connection :> IDisposable).Dispose()

                    idle.Clear()
                    fallback.Clear())
