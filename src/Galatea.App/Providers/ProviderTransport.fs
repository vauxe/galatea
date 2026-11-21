namespace Galatea.App.Providers

open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Http
open System.Net.WebSockets
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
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
    // Provider POSTs do not legitimately redirect. Following a 3xx could forward the request body and custom
    // authorization headers to another origin. Automatic response decompression matches ordinary HTTP clients.
    let http =
        new HttpClient(
            new SocketsHttpHandler(
                PooledConnectionLifetime = TimeSpan.FromMinutes 2.0,
                ConnectTimeout = TimeSpan.FromSeconds 10.0,
                AllowAutoRedirect = false,
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.All
            ),
            Timeout = Timeout.InfiniteTimeSpan
        )

    let private headerValue (response: HttpResponseMessage) (name: string) =
        match response.Headers.TryGetValues name with
        | true, values -> nonNull values |> Seq.tryFind (String.IsNullOrWhiteSpace >> not)
        | _ -> None

    /// The failure an unsuccessful response describes.
    let statusFailure (response: HttpResponseMessage) (details: string) =
        let requestId =
            headerValue response "x-request-id"
            |> Option.orElseWith (fun () -> headerValue response "request-id")

        let retryAfter =
            Failures.retryAfter
                DateTimeOffset.UtcNow
                (headerValue response "retry-after-ms")
                (Option.ofObj response.Headers.RetryAfter)

        Failures.status (int response.StatusCode) requestId retryAfter details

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

            let! response = http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)

            if response.IsSuccessStatusCode then
                return Ok response
            else
                use failed = response
                let! details = failureDetails model.maxEventBytes failed.Content cancellation
                return Error(statusFailure failed details)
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
            try
                match! send model url headers body cancellation with
                | Error failure -> return Error failure
                | Ok response ->
                    use response = response
                    // Owned by this read: the first failure reported by the consumer or the parser.
                    let failure = ref None

                    let onData raw =
                        raw <> "[DONE]"
                        && match Json.parse raw |> Result.map onEvent with
                           | Ok Next.Continue -> true
                           | Ok Next.Stop -> false
                           | Ok(Next.Fail reason)
                           | Error reason ->
                               failure.Value <- Some reason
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
            with :? TaskCanceledException when cancellation.IsCancellationRequested ->
                return raise (OperationCanceledException cancellation)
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
    let private properties (request: JsonObject) =
        let value = JsonObject()

        for pair in request do
            if pair.Key <> "input" then
                value[pair.Key] <-
                    match pair.Value with
                    | null -> null
                    | node -> node.DeepClone()

        value

    /// The remaining input when `request` extends the previous request input followed by its accepted output.
    let incremental (previous: JsonObject) ((responseId, output): ResponsesDialect.Continuation) (request: JsonObject) =
        let baseline =
            [| yield! (previous["input"] |> nonNull).AsArray() |> Seq.map nonNull
               yield! output |> List.map (fun raw -> JsonNode.Parse raw |> nonNull) |]

        let current = (request["input"] |> nonNull).AsArray()

        if
            JsonNode.DeepEquals(properties previous, properties request)
            && current.Count >= baseline.Length
            && (baseline
                |> Array.indexed
                |> Array.forall (fun (i, item) -> JsonNode.DeepEquals(item, current[i])))
        then
            Some(responseId, [| for i in baseline.Length .. current.Count - 1 -> (nonNull current[i]).DeepClone() |])
        else
            None

    /// The `response.create` message: incremental when it extends the previous exchange.
    let createMessage (full: JsonObject) (previous: (JsonObject * ResponsesDialect.Continuation) option) =
        let request = properties full
        request["type"] <- ProviderJson.text "response.create"
        request.Remove "stream" |> ignore

        match
            previous
            |> Option.bind (fun (prior, response) -> incremental prior response full)
        with
        | Some(id, input) ->
            request["previous_response_id"] <- ProviderJson.text id
            request["input"] <- JsonArray input
        | None -> request["input"] <- (full["input"] |> nonNull).DeepClone()

        request.ToJsonString()

    [<RequireQualifiedAccess>]
    type private Ending =
        | Finished
        /// The server lost the continuation or connection slot before output; one full retry follows.
        | RetryFull

    /// The server asks for a full retry with these codes when no output was produced.
    let private recoverable (event: JsonElement) =
        Json.peekText "type" event = Some "error"
        && match Json.present "error" event |> Option.bind (Json.peekText "code") with
           | Some("previous_response_not_found" | "websocket_connection_limit_reached") -> true
           | _ -> false

    type private Reader =
        { model: RequestModel
          canRecover: bool
          onEvent: JsonElement -> Next
          socket: ClientWebSocket
          buffer: byte array
          message: MemoryStream
          cancellation: CancellationToken }

    let private utf8 = UTF8Encoding(false, true)

    let rec private readFrom (reader: Reader) total outputObserved : Task<Result<Ending, Fault>> =
        task {
            let! frame = reader.socket.ReceiveAsync(reader.buffer.AsMemory(), reader.cancellation)

            if frame.MessageType = WebSocketMessageType.Close then
                raise (IOException "Responses socket closed before the response finished.")

            if frame.MessageType <> WebSocketMessageType.Text then
                return Error(Fault.malformed "Unexpected binary provider frame.")
            elif int reader.message.Length + frame.Count > reader.model.maxEventBytes then
                return Error(Fault.malformed $"A Responses message exceeds %d{reader.model.maxEventBytes} bytes.")
            elif total + frame.Count > reader.model.maxResponseBytes then
                return Error(Fault.malformed $"The Responses payload exceeds %d{reader.model.maxResponseBytes} bytes.")
            else
                reader.message.Write(reader.buffer, 0, frame.Count)
                let total = total + frame.Count

                if not frame.EndOfMessage then
                    return! readFrom reader total outputObserved
                else
                    let payload =
                        try
                            Ok(utf8.GetString(reader.message.GetBuffer(), 0, int reader.message.Length))
                        with :? DecoderFallbackException ->
                            Error(Fault.malformed "Responses returned invalid UTF-8.")

                    reader.message.SetLength 0L

                    match payload |> Result.bind Json.parse with
                    | Error failure -> return Error failure
                    | Ok event when reader.canRecover && not outputObserved && recoverable event ->
                        return Ok Ending.RetryFull
                    | Ok event ->
                        match reader.onEvent event with
                        | Next.Continue -> return! readFrom reader total (outputObserved || Failures.generated event)
                        | Next.Stop -> return Ok Ending.Finished
                        | Next.Fail failure -> return Error failure
        }

    /// Reads messages until the consumer stops. Each message and the whole response are bounded.
    let private readMessages (model: RequestModel) canRecover onEvent (socket: ClientWebSocket) cancellation =
        task {
            use message = new MemoryStream()

            return!
                readFrom
                    { model = model
                      canRecover = canRecover
                      onEvent = onEvent
                      socket = socket
                      buffer = Array.zeroCreate<byte> 8192
                      message = message
                      cancellation = cancellation }
                    0
                    false
        }

    [<RequireQualifiedAccess>]
    type private Connected =
        | Open
        | Rejected
        | Refused of Fault

    /// A leased connection has one reader and one writer. A completed response is its only continuation baseline.
    type private Connection() =
        let gate = obj ()
        let mutable socket: ClientWebSocket option = None
        let mutable disposed = false
        let mutable headers: (string * string) list = []
        let mutable previous: (JsonObject * ResponsesDialect.Continuation) option = None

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
                | Some value when value.State = WebSocketState.Open -> value
                | _ ->
                    reset ()
                    let value = new ClientWebSocket()
                    value.Options.CollectHttpResponseDetails <- true

                    for name, valueText in requestHeaders do
                        value.Options.SetRequestHeader(name, valueText)

                    socket <- Some value
                    value)

        let connect (endpoint: string) (value: ClientWebSocket) (cancellation: CancellationToken) =
            task {
                if value.State = WebSocketState.Open then
                    return Connected.Open
                else
                    let builder = UriBuilder endpoint
                    builder.Scheme <- if builder.Scheme = "https" then "wss" else "ws"

                    try
                        do! value.ConnectAsync(builder.Uri, ProviderHttpStream.http, cancellation)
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

                            return Connected.Refused(ProviderHttpStream.statusFailure response "")
                        | _ -> return raise failure
            }

        // One reconnect at most: a recovered retry runs with canRecover = false.
        let rec attempt
            (model: RequestModel)
            (requestHeaders: (string * string) list)
            (full: JsonObject)
            (onEvent: JsonElement -> Next)
            (completed: unit -> ResponsesDialect.Continuation option)
            (cancellation: CancellationToken)
            canRecover
            : Task<Result<unit, Fault> * SocketOutcome> =
            task {
                let endpoint = RequestModel.endpoint model "/responses"
                let value = current requestHeaders

                match! connect endpoint value cancellation with
                | Connected.Rejected ->
                    lock gate reset

                    let! result =
                        ProviderHttpStream.read model endpoint requestHeaders (full.ToJsonString()) onEvent cancellation

                    return result, SocketOutcome.UpgradeRejected
                | Connected.Refused failure ->
                    lock gate reset
                    return Error failure, SocketOutcome.NotUsed
                | Connected.Open ->
                    let message = createMessage full previous
                    // Consume the baseline before sending. A failed or cancelled request cannot retain it.
                    previous <- None
                    let bytes = Encoding.UTF8.GetBytes message
                    do! value.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, cancellation)

                    match! readMessages model canRecover onEvent value cancellation with
                    | Ok Ending.RetryFull ->
                        lock gate reset
                        return! attempt model requestHeaders full onEvent completed cancellation false
                    | Ok Ending.Finished ->
                        previous <- completed () |> Option.map (fun response -> full, response)
                        return Ok(), SocketOutcome.Completed
                    | Error failure ->
                        lock gate reset
                        return Error failure, SocketOutcome.NotUsed
            }

        member _.Read
            (model: RequestModel)
            (requestHeaders: (string * string) list)
            (httpOnly: bool)
            (body: string)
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

                let endpoint = RequestModel.endpoint model "/responses"

                let http () =
                    ProviderHttpStream.read model endpoint requestHeaders body onEvent cancellation

                if httpOnly then
                    let! result = http ()
                    return result, SocketOutcome.NotUsed
                else
                    let full = (JsonNode.Parse body |> nonNull).AsObject()

                    try
                        return! attempt model requestHeaders full onEvent completed cancellation true
                    with
                    | :? WebSocketException
                    | :? IOException as failure ->
                        lock gate reset

                        return
                            Error(
                                Fault.create
                                    ProviderErrorKind.Unavailable
                                    ("Provider transport failed: " + failure.Message)
                            ),
                            SocketOutcome.Transient
                    | failure ->
                        lock gate reset
                        return raise failure
            }

        interface IDisposable with
            member _.Dispose() =
                lock gate (fun () ->
                    disposed <- true
                    reset ())

    type private Key = string * string option * string

    /// Owns idle connections and per-Session fallback counts. Idle connections are bounded and evicted
    /// least recently used first. Concurrent leases never share a socket.
    type Pool(maximumIdle: int) =
        let gate = obj ()
        let idle = LinkedList<Key * Connection>()
        let fallback = Dictionary<Key, (string * string) list * int>()
        // Incremented when a Session ends, so a lease taken before cannot return its connection or decision.
        let generations = Dictionary<string, int>()
        let active = HashSet<Connection>()
        let mutable disposed = false

        let removeIdle predicate =
            for pair in idle |> Seq.filter predicate |> Seq.toArray do
                idle.Remove pair |> ignore
                (snd pair :> IDisposable).Dispose()

        do
            if maximumIdle < 0 then
                invalidArg (nameof maximumIdle) "Idle connection capacity must not be negative."

        let generation (session: string) =
            match generations.TryGetValue session with
            | true, value -> value
            | _ -> 0

        let lease (key: Key) headers =
            lock gate (fun () ->
                ObjectDisposedException.ThrowIf(disposed, typeof<Pool>)
                let _, _, session = key

                let failures =
                    match fallback.TryGetValue key with
                    | true, (known, failures) when known = headers -> failures
                    | _ -> 0

                let connection =
                    match idle |> Seq.tryFind (fun (owner, _) -> owner = key) with
                    | Some pair ->
                        idle.Remove pair |> ignore
                        snd pair
                    | None -> new Connection()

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
                    removeIdle (fun (owner, _) -> owner = key)
                    idle.AddLast((key, connection)) |> ignore

                    while idle.Count > maximumIdle do
                        let _, oldest = (nonNull idle.First).Value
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

                removeIdle (fun ((_, _, owner), _) -> owner = session))

        /// Streams one Responses request. Only API-key Responses uses WebSocket; other kinds use HTTP directly.
        member _.Read
            (
                model: RequestModel,
                session: string,
                headers: (string * string) list,
                body: string,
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
                            body
                            onEvent
                            cancellation
                else
                    let key: Key =
                        model.configuration.baseUrl, model.configuration.keyEnvironment, session

                    let connection, failures, leased = lease key headers
                    let mutable outcome = SocketOutcome.NotUsed

                    try
                        let! result, used =
                            connection.Read
                                model
                                headers
                                (Fallback.httpOnly failures)
                                body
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

                    for _, connection in idle do
                        (connection :> IDisposable).Dispose()

                    for connection in active do
                        (connection :> IDisposable).Dispose()

                    idle.Clear()
                    fallback.Clear())
