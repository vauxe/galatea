namespace Galatea.App

open System
open System.Collections.Generic
open System.IO
open System.Net.Http
open System.Runtime.ExceptionServices
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Core

module internal McpHttpClient =

    open McpHandshake
    open McpJsonRpcClient

    // Streamable HTTP is request/response, not a long-lived duplex byte pipe. Each call owns exactly one POST and
    // disposes its response as soon as the matching JSON-RPC id arrives, even when the server keeps an SSE body open.
    let internal connectHttp
        (callTimeout: TimeSpan)
        (maxResponseBytes: int)
        (url: string)
        (authorize: unit -> string option)
        : McpClient =
        if callTimeout <= TimeSpan.Zero then
            invalidArg (nameof callTimeout) "MCP call timeout must be positive"

        if maxResponseBytes <= 0 then
            invalidArg (nameof maxResponseBytes) "MCP response limit must be positive"

        match Uri.TryCreate(url, UriKind.Absolute) with
        | true, candidate ->
            match candidate |> Option.ofObj with
            | Some uri when
                (uri.Scheme = Uri.UriSchemeHttp || uri.Scheme = Uri.UriSchemeHttps)
                && not (String.IsNullOrWhiteSpace uri.Host)
                ->
                ()
            | _ -> invalidArg (nameof url) "MCP URL must be an absolute http or https URI"
        | _ -> invalidArg (nameof url) "MCP URL must be an absolute http or https URI"

        let http =
            new HttpClient(
                new SocketsHttpHandler(
                    PooledConnectionLifetime = TimeSpan.FromMinutes 2.0,
                    ConnectTimeout = TimeSpan.FromSeconds 10.0,
                    AllowAutoRedirect = false,
                    UseCookies = false,
                    AutomaticDecompression = Net.DecompressionMethods.All
                ),
                Timeout = Timeout.InfiniteTimeSpan
            )

        let lifetime = new CancellationTokenSource()
        // Session setup is exclusive so assignment cannot race: `initialize`, and re-initialization after a 404.
        // Ordinary calls release the gate before their request, so one slow tool does not block the mount.
        // A response to a server request bypasses this gate so it can be posted while its SSE call is active.
        let gate = new SemaphoreSlim(1, 1)
        let mutable nextId = 0
        let mutable sessionId: string option = None
        let mutable initializeParams: obj option = None
        let mutable sessionExpired = false
        let mutable disposed = 0
        let strictUtf8 = UTF8Encoding(false, true)

        let closeHttp () =
            if Interlocked.Exchange(&disposed, 1) = 0 then
                sessionId <- None
                lifetime.Cancel()
                http.Dispose()

        let nextRequestId () =
            let id = Interlocked.Increment(&nextId)

            if id <= 0 then
                closeHttp ()
                raise (InvalidOperationException "mcp request id space was exhausted")

            id

        let validateOutboundMessage (message: string) =
            try
                if strictUtf8.GetByteCount message > maxResponseBytes then
                    raise (
                        InvalidDataException(
                            sprintf "mcp HTTP message exceeds the configured %d bytes" maxResponseBytes
                        )
                    )
            with :? EncoderFallbackException as error ->
                raise (InvalidDataException("mcp HTTP message is not valid UTF-8", error))

        let resultFor
            expectedId
            (onServerRequest: JsonElement -> string -> unit)
            (message: string)
            : JsonElement option =
            try
                use doc = JsonDocument.Parse message

                match classifyRpcMessage doc.RootElement with
                | RpcUnrelated -> None
                | RpcServerRequest(id, method) ->
                    onServerRequest id method
                    None
                | RpcResponse(id, _) when id <> expectedId -> None
                | RpcResponse(_, Ok result) -> Some result
                | RpcResponse(_, Error reason) -> raise reason
            with :? JsonException as error ->
                raise (InvalidDataException("mcp response is not valid JSON", error))

        let acceptSession allowNewSession (response: HttpResponseMessage) =
            let mutable values: IEnumerable<string> = Seq.empty

            if response.Headers.TryGetValues("Mcp-Session-Id", &values) then
                let ids = List.ofSeq values

                match ids with
                | [ id ] when
                    not (String.IsNullOrWhiteSpace id)
                    && (id |> Seq.forall (fun c -> c >= '\u0021' && c <= '\u007e'))
                    ->
                    match sessionId with
                    | None when allowNewSession -> sessionId <- Some id
                    | None ->
                        raise (InvalidDataException "mcp server assigned a session outside the initialize response")
                    | Some current when current = id -> ()
                    | Some _ -> raise (InvalidDataException "mcp server changed its session id")
                | _ -> raise (InvalidDataException "mcp session id must be one visible-ASCII header value")

        let rec sendRequest (expectedId: int option) (allowNewSession: bool) (message: string) (ct: CancellationToken) =
            task {
                if Volatile.Read(&disposed) <> 0 then
                    raise (ObjectDisposedException "MCP HTTP client")

                validateOutboundMessage message

                use request = new HttpRequestMessage(HttpMethod.Post, url)
                let content = new ByteArrayContent(Utf8.encode message)
                content.Headers.ContentType <- Headers.MediaTypeHeaderValue("application/json", "utf-8")
                request.Content <- content

                request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream")
                |> ignore

                request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", protocolVersion)
                |> ignore

                match authorize () with
                | Some token ->
                    if
                        token.Length < 1
                        || token.Length > 16_384
                        || token |> Seq.exists (fun character -> character < '!' || character > '~')
                    then
                        invalidOp "MCP bearer credential must be bounded visible ASCII."

                    request.Headers.Authorization <- Headers.AuthenticationHeaderValue("Bearer", token)
                | None -> ()

                match sessionId with
                | Some id -> request.Headers.TryAddWithoutValidation("Mcp-Session-Id", id) |> ignore
                | None -> ()

                use! response = http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)

                if not response.IsSuccessStatusCode then
                    let expired = response.StatusCode = Net.HttpStatusCode.NotFound && sessionId.IsSome

                    if expired then
                        sessionId <- None
                        sessionExpired <- true

                    let! body =
                        if expired then
                            task {
                                try
                                    return! HttpBody.readUtf8 maxResponseBytes response.Content ct
                                with _ ->
                                    return ""
                            }
                        else
                            HttpBody.readUtf8 maxResponseBytes response.Content ct

                    let message =
                        sprintf "mcp HTTP %d: %s" (int response.StatusCode) (UnicodeText.prefixScalars 300 body)

                    if expired then
                        raise (McpSessionExpiredException message)
                    else
                        raise (Exception message)

                acceptSession allowNewSession response

                match expectedId with
                | None ->
                    let! body = HttpBody.readUtf8 maxResponseBytes response.Content ct

                    if response.StatusCode <> Net.HttpStatusCode.Accepted || body.Length <> 0 then
                        raise (InvalidDataException "mcp reverse response was not accepted with an empty HTTP 202")

                    return None
                | Some id ->
                    let mediaType =
                        match response.Content.Headers.ContentType with
                        | null -> ""
                        | contentType -> contentType.MediaType |> Option.ofObj |> Option.defaultValue ""

                    if String.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase) then
                        let! body = HttpBody.readUtf8 maxResponseBytes response.Content ct

                        if String.IsNullOrWhiteSpace body then
                            raise (InvalidDataException "mcp HTTP response contained no JSON-RPC message")

                        match
                            resultFor
                                id
                                (fun _ _ ->
                                    raise (
                                        InvalidDataException(
                                            "mcp HTTP application/json response cannot carry a server request"
                                        )
                                    ))
                                body
                        with
                        | Some result -> return Some result
                        | None ->
                            return
                                raise (InvalidDataException "mcp HTTP response contained no matching JSON-RPC response")
                    elif String.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase) then
                        let mutable result: JsonElement option = None
                        let reversePosts = System.Collections.Generic.List<Task>()

                        use reverseLifetime = CancellationTokenSource.CreateLinkedTokenSource ct

                        let! received =
                            task {
                                try
                                    do!
                                        HttpBody.readSse
                                            maxResponseBytes
                                            response.Content
                                            (fun data ->
                                                if String.IsNullOrWhiteSpace data then
                                                    true
                                                else
                                                    match
                                                        resultFor
                                                            id
                                                            (fun requestId method ->
                                                                if reversePosts.Count >= 16 then
                                                                    invalidOp
                                                                        "mcp server exceeded 16 reverse requests in one call"

                                                                reversePosts.Add(
                                                                    task {
                                                                        let! _ =
                                                                            sendRequest
                                                                                None
                                                                                false
                                                                                (clientRequestResponse
                                                                                    requestId
                                                                                    method)
                                                                                reverseLifetime.Token

                                                                        return ()
                                                                    }
                                                                ))
                                                            data
                                                    with
                                                    | Some value ->
                                                        result <- Some value
                                                        false
                                                    | None -> true)
                                            ct

                                    return
                                        result
                                        |> Option.defaultWith (fun () ->
                                            raise (
                                                InvalidDataException "mcp HTTP response contained no JSON-RPC message"
                                            ))
                                        |> Ok
                                with error ->
                                    reverseLifetime.Cancel()
                                    return Error error
                            }

                        // Connection maintenance cannot replace an already received tool result.
                        // Join reverse posts on every path before releasing the session gate.
                        try
                            do! Task.WhenAll reversePosts
                        with
                        | :? McpSessionExpiredException -> ()
                        | _ -> closeHttp ()

                        match received with
                        | Ok value -> return Some value
                        | Error error ->
                            ExceptionDispatchInfo.Capture(error).Throw()
                            return raise error
                    else
                        return
                            raise (
                                InvalidDataException(
                                    sprintf "mcp HTTP response has unsupported content type '%s'" mediaType
                                )
                            )
            }

        let execute
            (method: string)
            (expectedId: int option)
            (message: string)
            (cancellation: CancellationToken)
            : Task<JsonElement option> =
            task {
                use deadline =
                    CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellation)

                deadline.CancelAfter callTimeout
                let mutable acquired = false

                try
                    do! gate.WaitAsync deadline.Token
                    acquired <- true

                    // A 404 for an established session proves that request failed and is never retried here. Before a
                    // later Runtime-owned call, start the new session required by Streamable HTTP and keep the mounted
                    // catalog frozen; the subsequent exact tool name remains the owner-authorized contract.
                    if sessionExpired && method <> "initialize" then
                        match initializeParams with
                        | None -> invalidOp "mcp HTTP session expired before initialization was recorded"
                        | Some parameters ->
                            try
                                let id = nextRequestId ()

                                let initializeMessage =
                                    JsonSerializer.Serialize
                                        {| jsonrpc = "2.0"
                                           id = id
                                           method = "initialize"
                                           ``params`` = parameters |}

                                match! sendRequest (Some id) true initializeMessage deadline.Token with
                                | Some result -> validateInitializeResult result |> ignore
                                | None -> invalidOp "mcp initialize produced no response"

                                let initializedMessage =
                                    JsonSerializer.Serialize
                                        {| jsonrpc = "2.0"
                                           method = "notifications/initialized"
                                           ``params`` = emptyObj |}

                                let! _ = sendRequest None false initializedMessage deadline.Token
                                sessionExpired <- false
                            with error ->
                                sessionId <- None
                                raise error

                    if method <> "initialize" then
                        gate.Release() |> ignore
                        acquired <- false

                    let! result = sendRequest expectedId (method = "initialize") message deadline.Token

                    if acquired then
                        gate.Release() |> ignore
                        acquired <- false

                    return result
                with error ->
                    if acquired then
                        gate.Release() |> ignore

                    match error with
                    | :? OperationCanceledException when lifetime.IsCancellationRequested ->
                        return raise (ObjectDisposedException "MCP HTTP client")
                    | :? OperationCanceledException when cancellation.IsCancellationRequested ->
                        return
                            raise (
                                OperationCanceledException(sprintf "mcp call '%s' was cancelled" method, cancellation)
                            )
                    | :? OperationCanceledException ->
                        return
                            raise (
                                TimeoutException(
                                    sprintf "mcp call '%s' timed out after %gs" method callTimeout.TotalSeconds
                                )
                            )
                    | _ ->
                        let original = ExceptionDispatchInfo.Capture error
                        original.Throw()
                        return raise error
            }

        let notify method params' =
            task {
                let message =
                    JsonSerializer.Serialize
                        {| jsonrpc = "2.0"
                           method = method
                           ``params`` = params' |}

                let! _ = execute method None message CancellationToken.None
                return ()
            }

        let call method params' cancellation =
            task {
                let id = nextRequestId ()

                let message =
                    JsonSerializer.Serialize
                        {| jsonrpc = "2.0"
                           id = id
                           method = method
                           ``params`` = params' |}

                try
                    match! execute method (Some id) message cancellation with
                    | Some result ->
                        if method = "initialize" then
                            initializeParams <- Some params'

                        return result
                    | None -> return raise (InvalidDataException "mcp call produced no response")
                with
                | :? TimeoutException
                | :? OperationCanceledException as stopped when method <> "initialize" ->
                    // Closing the HTTP request does not cancel the server's work. As in the MCP base
                    // protocol, tell the server that the client stopped waiting.
                    (notify
                        "notifications/cancelled"
                        {| requestId = id
                           reason = stopped.Message |})
                        .ContinueWith(
                            (fun (failed: Task) -> failed.Exception |> ignore),
                            TaskContinuationOptions.OnlyOnFaulted
                        )
                    |> ignore

                    ExceptionDispatchInfo.Capture(stopped).Throw()
                    return raise stopped
            }

        let dispose () =
            closeHttp ()
            lifetime.Dispose()

        { call = call
          notify = notify
          isClosed = fun () -> Volatile.Read(&disposed) = 1
          dispose = dispose }
