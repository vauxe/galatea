namespace Galatea.App.Tools

open System
open System.Collections.Generic
open System.IO
open System.Net.Http
open System.Runtime.ExceptionServices
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.App.Common

module internal McpHttpClient =

    open McpHandshake
    open McpJsonRpcClient

    // Each initialization owns a distinct object, even if the server reuses its session ID.
    type private HttpSession =
        { mutable id: string option
          mutable expired: bool }

    let internal validateCredential =
        function
        | Some(token: string) when
            token.Length < 1
            || token.Length > 16_384
            || token |> Seq.exists (fun character -> character < '!' || character > '~')
            ->
            Error "MCP bearer credential must be bounded visible ASCII."
        | token -> Ok token

    let private validateOutboundMessage (strictUtf8: Encoding) maxResponseBytes (message: string) =
        try
            if strictUtf8.GetByteCount message > maxResponseBytes then
                raise (
                    InvalidDataException(sprintf "mcp HTTP message exceeds the configured %d bytes" maxResponseBytes)
                )
        with :? EncoderFallbackException as error ->
            raise (InvalidDataException("mcp HTTP message is not valid UTF-8", error))

    let private resultFor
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

    let private acceptSession (session: HttpSession) allowNewSession (response: HttpResponseMessage) =
        let mutable values: IEnumerable<string> = Seq.empty

        if response.Headers.TryGetValues("Mcp-Session-Id", &values) then
            let ids = List.ofSeq values

            match ids with
            | [ id ] when
                not (String.IsNullOrWhiteSpace id)
                && (id |> Seq.forall (fun c -> c >= '\u0021' && c <= '\u007e'))
                ->
                match session.id with
                | None when allowNewSession -> session.id <- Some id
                | None -> raise (InvalidDataException "mcp server assigned a session outside the initialize response")
                | Some current when current = id -> ()
                | Some _ -> raise (InvalidDataException "mcp server changed its session id")
            | _ -> raise (InvalidDataException "mcp session id must be one visible-ASCII header value")

    let private readJsonResponse maxResponseBytes id (response: HttpResponseMessage) ct =
        task {
            let! body = HttpBody.readUtf8 maxResponseBytes response.Content ct

            if String.IsNullOrWhiteSpace body then
                raise (InvalidDataException "mcp HTTP response contained no JSON-RPC message")

            match
                resultFor
                    id
                    (fun _ _ ->
                        raise (
                            InvalidDataException("mcp HTTP application/json response cannot carry a server request")
                        ))
                    body
            with
            | Some result -> return Some result
            | None -> return raise (InvalidDataException "mcp HTTP response contained no matching JSON-RPC response")
        }

    let private readSseResponse
        maxResponseBytes
        closeHttp
        (sendReverse: JsonElement -> string -> CancellationToken -> Task<unit>)
        id
        (response: HttpResponseMessage)
        (ct: CancellationToken)
        =
        task {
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
                                                        raise (
                                                            InvalidDataException
                                                                "mcp server exceeded 16 reverse requests in one call"
                                                        )

                                                    reversePosts.Add(
                                                        task {
                                                            let! _ =
                                                                sendReverse requestId method reverseLifetime.Token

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
                                raise (InvalidDataException "mcp HTTP response contained no JSON-RPC message"))
                            |> Ok
                    // boundary: SSE stream reader captures failure so reverse posts are cancelled and joined before rethrowing.
                    with error ->
                        reverseLifetime.Cancel()
                        return Error error
                }

            // Connection maintenance cannot replace an already received tool result.
            // Join reverse posts on every path before releasing the response.
            try
                do! Task.WhenAll reversePosts
            with
            | :? OperationCanceledException when reverseLifetime.IsCancellationRequested -> ()
            | :? McpSessionExpiredException -> ()
            // boundary: Failed reverse-post maintenance closes the HTTP client without overwriting the primary response.
            | _ -> closeHttp ()

            match received with
            | Ok value -> return Some value
            | Error error ->
                ExceptionDispatchInfo.Capture(error).Throw()
                return raise error
        }

    type private HttpConnection
        (callTimeout: TimeSpan, maxResponseBytes: int, url: string, authorize: unit -> string option) =
        do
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
        let mutable session = { id = None; expired = false }
        let mutable initializeParams: obj option = None
        let mutable disposed = 0
        let strictUtf8 = UTF8Encoding(false, true)

        let closeHttp () =
            if Interlocked.Exchange(&disposed, 1) = 0 then
                lifetime.Cancel()
                http.Dispose()

        let nextRequestId () =
            let id = Interlocked.Increment(&nextId)

            if id <= 0 then
                closeHttp ()
                raise (InvalidOperationException "mcp request id space was exhausted")

            id

        let rec sendRequest
            (session: HttpSession)
            (expectedId: int option)
            (allowNewSession: bool)
            (message: string)
            (ct: CancellationToken)
            =
            task {
                if Volatile.Read(&disposed) <> 0 then
                    raise (ObjectDisposedException "MCP HTTP client")

                validateOutboundMessage strictUtf8 maxResponseBytes message

                use request = new HttpRequestMessage(HttpMethod.Post, url)
                let content = new ByteArrayContent(Utf8.encode message)
                content.Headers.ContentType <- Headers.MediaTypeHeaderValue("application/json", "utf-8")
                request.Content <- content

                request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream")
                |> ignore

                request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", protocolVersion)
                |> ignore

                match
                    authorize ()
                    |> validateCredential
                    |> Result.defaultWith (InvalidDataException >> raise)
                with
                | Some token -> request.Headers.Authorization <- Headers.AuthenticationHeaderValue("Bearer", token)
                | None -> ()

                match session.id with
                | Some id -> request.Headers.TryAddWithoutValidation("Mcp-Session-Id", id) |> ignore
                | None -> ()

                use! response = http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)

                if not response.IsSuccessStatusCode then
                    let expired = response.StatusCode = Net.HttpStatusCode.NotFound && session.id.IsSome

                    if expired then
                        Volatile.Write(&session.expired, true)

                    let! body =
                        if expired then
                            task {
                                try
                                    return! HttpBody.readUtf8 maxResponseBytes response.Content ct
                                // boundary: The body only enriches the expiry message; reading it is best effort.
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
                        raise (HttpRequestException(message, null, response.StatusCode))

                acceptSession session allowNewSession response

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
                        return! readJsonResponse maxResponseBytes id response ct
                    elif String.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase) then
                        return!
                            readSseResponse
                                maxResponseBytes
                                closeHttp
                                (fun requestId method reverseCancellation ->
                                    task {
                                        let! _ =
                                            sendRequest
                                                session
                                                None
                                                false
                                                (clientRequestResponse requestId method)
                                                reverseCancellation

                                        return ()
                                    })
                                id
                                response
                                ct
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
                let mutable dispatched: HttpSession option = None

                try
                    do! gate.WaitAsync deadline.Token
                    acquired <- true

                    // A 404 for an established session proves that request failed and is never retried here. Before a
                    // later Runtime-owned call, start the new session required by Streamable HTTP and keep the mounted
                    // catalog frozen; the subsequent exact tool name remains the owner-authorized contract.
                    if Volatile.Read(&session.expired) && method <> "initialize" then
                        match initializeParams with
                        | None -> invalidOp "mcp HTTP session expired before initialization was recorded"
                        | Some parameters ->
                            session <- { id = None; expired = true }
                            let initializing = session

                            // Failed setup leaves this generation expired for the next caller.
                            let id = nextRequestId ()

                            let initializeMessage =
                                JsonSerializer.Serialize
                                    {| jsonrpc = "2.0"
                                       id = id
                                       method = "initialize"
                                       ``params`` = parameters |}

                            match! sendRequest initializing (Some id) true initializeMessage deadline.Token with
                            | Some result ->
                                validateInitializeResult result
                                |> Result.defaultWith (InvalidDataException >> raise)
                                |> ignore
                            | None -> raise (InvalidDataException "mcp initialize produced no response")

                            let initializedMessage =
                                JsonSerializer.Serialize
                                    {| jsonrpc = "2.0"
                                       method = "notifications/initialized"
                                       ``params`` = emptyObj |}

                            let! _ = sendRequest initializing None false initializedMessage deadline.Token
                            Volatile.Write(&initializing.expired, false)

                    let selected = session
                    dispatched <- Some selected

                    if method <> "initialize" then
                        gate.Release() |> ignore
                        acquired <- false

                    let! result = sendRequest selected expectedId (method = "initialize") message deadline.Token

                    if acquired then
                        gate.Release() |> ignore
                        acquired <- false

                    return result
                with error ->
                    if acquired then
                        gate.Release() |> ignore

                    let reason =
                        match error with
                        | :? OperationCanceledException when lifetime.IsCancellationRequested ->
                            ObjectDisposedException "MCP HTTP client" :> exn
                        | :? OperationCanceledException when cancellation.IsCancellationRequested ->
                            OperationCanceledException(sprintf "mcp call '%s' was cancelled" method, cancellation)
                            :> exn
                        | :? OperationCanceledException ->
                            TimeoutException(
                                sprintf "mcp call '%s' timed out after %gs" method callTimeout.TotalSeconds
                            )
                            :> exn
                        | _ -> error

                    match dispatched, expectedId, reason with
                    | Some selected, Some id, (:? TimeoutException | :? OperationCanceledException) when
                        method <> "initialize"
                        ->
                        // Cancellation belongs to the original request's session; it must not initialize another one.
                        (task {
                            use cancellationDeadline =
                                CancellationTokenSource.CreateLinkedTokenSource lifetime.Token

                            cancellationDeadline.CancelAfter callTimeout

                            let message =
                                JsonSerializer.Serialize
                                    {| jsonrpc = "2.0"
                                       method = "notifications/cancelled"
                                       ``params`` =
                                        {| requestId = id
                                           reason = reason.Message |} |}

                            let! _ = sendRequest selected None false message cancellationDeadline.Token
                            return ()
                        })
                            .ContinueWith(
                                (fun (failed: Task) -> failed.Exception |> ignore),
                                TaskContinuationOptions.OnlyOnFaulted
                            )
                        |> ignore
                    | _ -> ()

                    ExceptionDispatchInfo.Capture(reason).Throw()
                    return raise reason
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

                match! execute method (Some id) message cancellation with
                | Some result ->
                    if method = "initialize" then
                        initializeParams <- Some params'

                    return result
                | None -> return raise (InvalidDataException "mcp call produced no response")
            }

        let dispose () =
            closeHttp ()
            lifetime.Dispose()

        member _.Client =
            { call = call
              notify = notify
              isClosed = fun () -> Volatile.Read(&disposed) = 1
              dispose = dispose }

    // Each call owns one response; only initialization is serialized by the connection owner.
    let internal connectHttp callTimeout maxResponseBytes url authorize : McpClient =
        HttpConnection(callTimeout, maxResponseBytes, url, authorize).Client
