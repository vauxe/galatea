namespace Galatea.App

open System
open System.IO
open System.Diagnostics
open System.Collections.Generic
open System.Collections.Concurrent
open System.Net.Http
open System.Runtime.ExceptionServices
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

// Mounts an owner-configured MCP server's tools as App bindings behind `tools/call`. Results are untrusted text/media
// admitted as `Returned`; stdio and Streamable HTTP responses are correlated by JSON-RPC id.
module Mcp =

    // The one MCP protocol revision this client supports and advertises in `initialize`. Accepting an older response
    // would also require using that negotiated version on later HTTP requests; pretending otherwise is not compatible.
    // Sent as the `MCP-Protocol-Version` header on HTTP requests too.
    [<Literal>]
    let private protocolVersion = "2025-11-25"

    let private validateInitializeResult (initRes: JsonElement) =
        if initRes.ValueKind <> JsonValueKind.Object then
            invalidOp "mcp initialize result must be a JSON object"

        match initRes.TryGetProperty "protocolVersion" with
        | true, version when
            version.ValueKind = JsonValueKind.String
            && version.GetString() = protocolVersion
            ->
            ()
        | _ -> invalidOp (sprintf "mcp server did not negotiate protocol version %s" protocolVersion)

        let capabilities =
            match initRes.TryGetProperty "capabilities" with
            | true, value when value.ValueKind = JsonValueKind.Object -> value
            | false, _ -> invalidOp "mcp initialize result is missing object 'capabilities'"
            | true, _ -> invalidOp "mcp initialize result field 'capabilities' must be an object"

        let serverInfo =
            match initRes.TryGetProperty "serverInfo" with
            | true, value when value.ValueKind = JsonValueKind.Object -> value
            | false, _ -> invalidOp "mcp initialize result is missing object 'serverInfo'"
            | true, _ -> invalidOp "mcp initialize result field 'serverInfo' must be an object"

        let requireServerInfoString (name: string) =
            match serverInfo.TryGetProperty name with
            | true, value when value.ValueKind = JsonValueKind.String -> ()
            | _ -> invalidOp (sprintf "mcp initialize serverInfo.%s must be a string" name)

        requireServerInfoString "name"
        requireServerInfoString "version"

        // Known capability declarations are objects in this protocol revision. A scalar must not silently become
        // either an advertised or absent capability.
        for name in [ "tools"; "resources"; "prompts" ] do
            match capabilities.TryGetProperty name with
            | false, _ -> ()
            | true, value when value.ValueKind = JsonValueKind.Object -> ()
            | true, _ -> invalidOp (sprintf "mcp initialize capability '%s' must be an object" name)

        capabilities

    // A line-oriented duplex transport (one JSON-RPC message per line). Abstracted behind a record so the client
    // is testable against an in-memory server without spawning a process.
    type Transport =
        { send: string -> Task<unit> // write one message line
          receive: unit -> Task<string option> // read one message line; None = closed
          dispose: unit -> unit }

    // stdio transport over a spawned process: its stdin/stdout carry newline-delimited JSON-RPC. stderr is the
    // server's own diagnostics; we don't read it (drain it so the pipe can't fill and block the child).
    let stdioTransport (maxMessageBytes: int) (command: string) (args: string list) : Transport =
        if maxMessageBytes <= 0 then
            invalidArg (nameof maxMessageBytes) "MCP stdio messages require a positive byte limit."

        let psi =
            ProcessStartInfo(
                command,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            )

        for a in args do
            psi.ArgumentList.Add a

        let proc = new Process(StartInfo = psi)
        proc.Start() |> ignore

        // Drain diagnostics as bytes. Line-oriented APIs accumulate an unterminated line without a bound. Disposal does
        // not join this task: an unconfined descendant may inherit stderr after the root process has already stopped.
        task {
            try
                do! proc.StandardError.BaseStream.CopyToAsync Stream.Null
            with _ ->
                ()
        }
        |> ignore

        let strictUtf8 = UTF8Encoding(false, true)

        let receive =
            BoundedIO.utf8LineReader maxMessageBytes "mcp stdio message" proc.StandardOutput.BaseStream

        let oversized () =
            InvalidDataException(sprintf "mcp stdio message exceeds the configured %d bytes" maxMessageBytes)

        // Calls may overlap, and a timed-out call can leave its deliberately unawaited send in flight. Serialize raw
        // UTF-8 writes so the process boundary has one explicit encoding and preserves line framing.
        let sendGate = new SemaphoreSlim(1, 1)

        { send =
            fun line ->
                task {
                    let bytes =
                        try
                            strictUtf8.GetBytes line
                        with :? EncoderFallbackException as error ->
                            raise (InvalidDataException("mcp stdio message is not valid UTF-8", error))

                    if bytes.Length > maxMessageBytes then
                        raise (oversized ())

                    do! sendGate.WaitAsync()

                    try
                        do! proc.StandardInput.BaseStream.WriteAsync(bytes.AsMemory())
                        do! proc.StandardInput.BaseStream.WriteAsync([| byte '\n' |].AsMemory())
                        do! proc.StandardInput.BaseStream.FlushAsync()
                    finally
                        sendGate.Release() |> ignore
                }
          receive = receive
          dispose =
            fun () ->
                try
                    if not proc.HasExited then
                        proc.Kill true

                    if not (proc.WaitForExit 5000) then
                        raise (TimeoutException "MCP stdio process did not stop after it was killed")

                finally
                    proc.Dispose()
                    sendGate.Dispose() }


    // A connected client: one reader loop matches each response to its pending request by id, so calls are safely
    // concurrent over the single pipe. `call` awaits a result; `notify` fires a no-id notification.
    type Client =
        { call: string -> obj -> Task<JsonElement> // method, params → the `result` element (raises on error/close)
          notify: string -> obj -> Task<unit>
          dispose: unit -> unit }

    let private emptyObj: obj = Dictionary<string, obj>() // serializes to {}

    // One JSON-RPC 2.0 envelope validator shared by both transports.
    type private RpcMessage =
        | RpcUnrelated // notification, or a response outside this client's integer id space
        | RpcServerRequest of id: JsonElement * method: string
        | RpcResponse of id: int * outcome: Result<JsonElement, exn>

    let private isIntegerRequestId (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Number then
            false
        else
            let raw = value.GetRawText()
            let start = if raw[0] = '-' then 1 else 0
            start < raw.Length && (raw.Substring(start) |> Seq.forall Char.IsAsciiDigit)

    let private clientRequestResponse (id: JsonElement) (method: string) =
        if method = "ping" then
            JsonSerializer.Serialize
                {| jsonrpc = "2.0"
                   id = id
                   result = emptyObj |}
        else
            let code, message =
                if method = "elicitation/create" then
                    -32602, "elicitation capability was not declared by this client"
                else
                    -32601, "client method is not supported"

            JsonSerializer.Serialize
                {| jsonrpc = "2.0"
                   id = id
                   error = {| code = code; message = message |} |}

    let private classifyRpcMessage (root: JsonElement) : RpcMessage =
        if root.ValueKind <> JsonValueKind.Object then
            raise (InvalidDataException "mcp message must be a JSON object")

        match root.TryGetProperty "jsonrpc" with
        | true, version when version.ValueKind = JsonValueKind.String && version.GetString() = "2.0" -> ()
        | _ -> raise (InvalidDataException "mcp message must declare jsonrpc 2.0")

        match root.TryGetProperty "method" with
        | true, methodElement when methodElement.ValueKind = JsonValueKind.String ->
            if root.TryGetProperty("result") |> fst || root.TryGetProperty("error") |> fst then
                raise (InvalidDataException "mcp request or notification cannot contain result or error")

            match root.TryGetProperty "id" with
            | false, _ -> RpcUnrelated
            | true, id when id.ValueKind = JsonValueKind.String ->
                RpcServerRequest(id.Clone(), methodElement.GetString())
            | true, id when isIntegerRequestId id -> RpcServerRequest(id.Clone(), methodElement.GetString())
            | true, _ -> raise (InvalidDataException "mcp request id must be a string or integer")
        | true, _ -> raise (InvalidDataException "mcp request or notification method must be a string")
        | false, _ ->
            match root.TryGetProperty "id" with
            | true, idElement when isIntegerRequestId idElement ->
                match idElement.TryGetInt32() with
                | true, id ->
                    match root.TryGetProperty "error", root.TryGetProperty "result" with
                    | (true, error), (false, _) ->
                        // The server is byte-untrusted: bound the error text (the success path caps content/
                        // structuredContent; this error path must too) so a huge payload can't flood the ledger.
                        let raw = error.GetRawText()

                        let raw =
                            if Format.scalarCount raw > 2000 then
                                Format.prefixScalars 2000 raw + "… (truncated)"
                            else
                                raw

                        RpcResponse(id, Error(Exception("mcp error: " + raw)))
                    | (false, _), (true, result) -> RpcResponse(id, Ok(result.Clone())) // Clone: detach from the disposed doc
                    | _ ->
                        RpcResponse(
                            id,
                            Error(InvalidDataException "mcp response must contain exactly one of result or error")
                        )
                | false, _ -> RpcUnrelated // a valid integer outside this client's Int32 id space is necessarily unknown
            | true, idElement when idElement.ValueKind = JsonValueKind.String -> RpcUnrelated
            | true, _ -> raise (InvalidDataException "mcp response id must be a string or integer")
            | false, _ -> raise (InvalidDataException "mcp response must contain an id")

    let connect (callTimeout: TimeSpan) (t: Transport) : Client =
        if callTimeout <= TimeSpan.Zero then
            invalidArg (nameof callTimeout) "MCP call timeout must be positive"

        let pending = ConcurrentDictionary<int, TaskCompletionSource<JsonElement>>()
        let mutable nextId = 0
        let mutable closeReason: exn = null // null while open; published atomically when the reader stops

        let closeCompleted =
            TaskCompletionSource<exn> TaskCreationOptions.RunContinuationsAsynchronously

        let mutable reverseResponses = 0

        let failAllPending (reason: exn) =
            for kv in pending do
                match pending.TryRemove kv.Key with
                | true, waiter -> waiter.TrySetException reason |> ignore
                | false, _ -> ()

        // `dispose` is the transport's synchronous cleanup boundary. Publish pending-call failure only after it returns,
        // and make concurrent close paths join the same cleanup rather than racing to report an earlier state.
        let close (reason: exn) =
            if isNull (Interlocked.CompareExchange(&closeReason, reason, null)) then
                let settled =
                    try
                        t.dispose ()
                        reason
                    with cleanup ->
                        AggregateException("mcp transport cleanup failed", reason, cleanup) :> exn

                Volatile.Write(&closeReason, settled)
                failAllPending settled
                closeCompleted.TrySetResult settled |> ignore
                settled
            else
                try
                    closeCompleted.Task.GetAwaiter().GetResult()
                with error ->
                    error

        let respondToServerRequest (id: JsonElement) (method: string) =
            if Interlocked.Increment(&reverseResponses) > 16 then
                Interlocked.Decrement(&reverseResponses) |> ignore

                close (InvalidDataException "mcp server exceeded 16 concurrent reverse requests")
                |> ignore
            else
                (task {
                    try
                        let sendTask = t.send (clientRequestResponse id method)

                        try
                            do! sendTask.WaitAsync callTimeout
                        with error ->
                            // WaitAsync does not cancel the physical write. Closing the transport releases it; observe a
                            // late write fault without making the sole reader wait for this response.
                            sendTask.ContinueWith(
                                (fun (failed: Task) -> failed.Exception |> ignore),
                                TaskContinuationOptions.OnlyOnFaulted
                            )
                            |> ignore

                            close error |> ignore
                    finally
                        Interlocked.Decrement(&reverseResponses) |> ignore
                })
                |> ignore

        // A single response is routed to its waiter. Notifications and unknown ids are ignored. Base-protocol ping is
        // answered; requests for capabilities this client did not advertise receive an immediate protocol error.
        let dispatch (line: string) =
            use doc = JsonDocument.Parse line

            match classifyRpcMessage doc.RootElement with
            | RpcUnrelated -> ()
            | RpcServerRequest(id, method) -> respondToServerRequest id method
            | RpcResponse(id, outcome) ->
                match pending.TryRemove id with
                | true, tcs ->
                    match outcome with
                    | Ok result -> tcs.TrySetResult result |> ignore
                    | Error reason -> tcs.TrySetException reason |> ignore
                | _ -> () // unknown id — ignore

        let reader =
            task {
                let mutable reason: exn = Exception "mcp transport closed"

                try
                    let mutable go = true

                    while go do
                        let! line = t.receive ()

                        match line with
                        | None -> go <- false
                        | Some l -> dispatch l
                with error ->
                    reason <- error

                close reason |> ignore
            }

        reader |> ignore // hot background loop; tied to the transport's lifetime (dispose closes the transport →
        // `receive` returns None → this loop ends; no separate join needed)

        let call (method: string) (params': obj) : Task<JsonElement> =
            task {
                let id = Interlocked.Increment(&nextId)

                if id <= 0 then
                    raise (close (InvalidOperationException "mcp request id space was exhausted"))

                let tcs =
                    TaskCompletionSource<JsonElement> TaskCreationOptions.RunContinuationsAsynchronously

                pending.[id] <- tcs
                // A deadline that EVICTS the pending entry if no response arrives — transport hygiene, not model-call
                // ceiling. Without it an unresponsive server would orphan one tcs per call for the process's life.
                // Disposed when the call resolves, so a normal response cancels the timer.
                use cts = new CancellationTokenSource()

                use _evict =
                    cts.Token.Register(fun () ->
                        let timeout =
                            TimeoutException(
                                sprintf "mcp call '%s' timed out after %gs" method callTimeout.TotalSeconds
                            )

                        // Response dispatch and the deadline compete for ownership of this exact waiter. A timer that
                        // loses must do nothing; otherwise it can close a connection after the call already succeeded.
                        match pending.TryRemove id with
                        | true, waiter ->
                            let settled = close timeout
                            waiter.TrySetException settled |> ignore
                        | false, _ -> ())
                // re-check AFTER inserting: if the reader closed the transport in the window between our check and
                // the insert, fail this call now (failAllPending may have already passed our id) rather than awaiting
                // a response that will never come.
                let stopped = Volatile.Read(&closeReason)

                if not (isNull stopped) then
                    pending.TryRemove id |> ignore
                    tcs.TrySetException(close stopped) |> ignore
                else
                    // The stdio write and response are independent: await the response waiter while a send failure is
                    // wired back to the same call. This preserves correlation without serializing independent calls.
                    let sendTask =
                        t.send (
                            JsonSerializer.Serialize
                                {| jsonrpc = "2.0"
                                   id = id
                                   method = method
                                   ``params`` = params' |}
                        )

                    sendTask.ContinueWith(
                        (fun (st: Task) ->
                            close (
                                if isNull st.Exception then
                                    Exception "mcp send failed"
                                else
                                    st.Exception.GetBaseException()
                            )
                            |> ignore),
                        TaskContinuationOptions.OnlyOnFaulted
                    )
                    |> ignore

                    cts.CancelAfter callTimeout // arm the eviction deadline (cancelled on dispose when the call resolves)

                return! tcs.Task
            }

        let notify (method: string) (params': obj) : Task<unit> =
            let stopped = Volatile.Read(&closeReason)

            if isNull stopped then
                t.send (
                    JsonSerializer.Serialize
                        {| jsonrpc = "2.0"
                           method = method
                           ``params`` = params' |}
                )
            else
                Task.FromException<unit>(close stopped)

        { call = call
          notify = notify
          dispose = fun () -> close (ObjectDisposedException "MCP client") |> ignore }

    // Streamable HTTP is request/response, not a long-lived duplex byte pipe. Each call owns exactly one POST and
    // disposes its response as soon as the matching JSON-RPC id arrives, even when the server keeps an SSE body open.
    type private SessionExpiredException(message: string) =
        inherit Exception(message)

    let private connectHttp (callTimeout: TimeSpan) (maxResponseBytes: int) (url: string) : Client =
        if callTimeout <= TimeSpan.Zero then
            invalidArg (nameof callTimeout) "MCP call timeout must be positive"

        if maxResponseBytes <= 0 then
            invalidArg (nameof maxResponseBytes) "MCP response limit must be positive"

        match Uri.TryCreate(url, UriKind.Absolute) with
        | true, uri when
            (uri.Scheme = Uri.UriSchemeHttp || uri.Scheme = Uri.UriSchemeHttps)
            && not (String.IsNullOrWhiteSpace uri.Host)
            ->
            ()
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
        // Owner-initiated calls stay ordered so session assignment cannot race. A response to a server request bypasses
        // this gate so it can be posted while the originating SSE call is still active.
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
            let mutable values: IEnumerable<string> = null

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
                        sprintf
                            "mcp HTTP %d: %s"
                            (int response.StatusCode)
                            (if Format.scalarCount body > 300 then
                                 Format.prefixScalars 300 body
                             else
                                 body)

                    if expired then
                        raise (SessionExpiredException message)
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
                        | contentType -> contentType.MediaType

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
                                                                    (clientRequestResponse requestId method)
                                                                    ct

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

                        match result with
                        | Some value ->
                            try
                                do! Task.WhenAll reversePosts
                                return Some value
                            with
                            | :? SessionExpiredException as error -> return raise error
                            | error ->
                                closeHttp ()
                                return raise error
                        | None -> return raise (InvalidDataException "mcp HTTP response contained no JSON-RPC message")
                    else
                        return
                            raise (
                                InvalidDataException(
                                    sprintf "mcp HTTP response has unsupported content type '%s'" mediaType
                                )
                            )
            }

        let execute (method: string) (expectedId: int option) (message: string) : Task<JsonElement option> =
            task {
                use deadline = CancellationTokenSource.CreateLinkedTokenSource lifetime.Token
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

                    let! result = sendRequest expectedId (method = "initialize") message deadline.Token
                    gate.Release() |> ignore
                    acquired <- false
                    return result
                with error ->
                    if acquired then
                        gate.Release() |> ignore

                    match error with
                    | :? OperationCanceledException when lifetime.IsCancellationRequested ->
                        return raise (ObjectDisposedException "MCP HTTP client")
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
                        return Unchecked.defaultof<JsonElement option>
            }

        let call method params' =
            task {
                let id = nextRequestId ()

                let message =
                    JsonSerializer.Serialize
                        {| jsonrpc = "2.0"
                           id = id
                           method = method
                           ``params`` = params' |}

                match! execute method (Some id) message with
                | Some result ->
                    if method = "initialize" then
                        initializeParams <- Some params'

                    return result
                | None -> return raise (InvalidDataException "mcp call produced no response")
            }

        let notify method params' =
            task {
                let message =
                    JsonSerializer.Serialize
                        {| jsonrpc = "2.0"
                           method = method
                           ``params`` = params' |}

                let! _ = execute method None message
                return ()
            }

        let dispose () =
            closeHttp ()
            lifetime.Dispose()

        { call = call
          notify = notify
          dispose = dispose }

    // ---- mapping an MCP tools/call result to an honest, multimodal ToolOutcome ----

    // MCP tools/call requires an arguments object. Preserve valid input exactly and reject anything else; changing bad
    // input into `{}` would fabricate a different request.
    let private parseArguments (ToolArgs argsJson) : Result<JsonElement, string> =
        MachineJson.parseObject "MCP tool arguments" argsJson

    // The server is owner-trusted to run, but its bytes are untrusted. Text stays complete and flows through the one
    // Oversized boundary that preserves it in a blob. Binary media has a hard ingest bound; crossing it is Uncertain,
    // never a truncated or fabricated Returned result.
    [<Literal>]
    let private maxImageBytes = 8388608 // 8 MiB per decoded image

    let private decodeImage (label: string) (mediaType: string) (encoded: string) : Result<byte[], string> =
        if not (Format.isImageMediaType mediaType) then
            Error(sprintf "%s has unsupported media type: %s" label mediaType)
        elif encoded.Length > maxImageBytes / 3 * 4 + 8 then
            Error(sprintf "%s exceeded the 8 MiB ingest bound" label)
        else
            try
                let bytes = Convert.FromBase64String encoded

                if bytes.Length <= maxImageBytes then
                    Ok bytes
                else
                    Error(sprintf "%s exceeded the 8 MiB ingest bound" label)
            with :? FormatException ->
                Error(sprintf "%s contained invalid base64" label)

    // result.content is an array of content items: {type:"text",text} | {type:"image",data(base64),mimeType} | … . Text
    // becomes Text content; an image becomes native Image content via the BlobStore port. An MCP `isError:true` is the
    // tool's OWN failure and remains an opaque Returned. Unsupported/malformed/oversized content makes the received
    // result Uncertain rather than silently dropping bytes.
    let private resultToOutcome (blobs: BlobStore) (res: JsonElement) : Task<ToolOutcome> =
        task {
            let parts = ResizeArray<ContentPart>()
            let issues = ResizeArray<string>()

            let structuredContent =
                match res.TryGetProperty "structuredContent" with
                | true, sc when sc.ValueKind = JsonValueKind.Object -> Some sc
                | true, _ ->
                    issues.Add "structuredContent was not an object"
                    None
                | false, _ -> None

            let contentItems =
                match res.TryGetProperty "content" with
                | true, arr when arr.ValueKind = JsonValueKind.Array -> [ for b in arr.EnumerateArray() -> b ]
                | false, _ when structuredContent.IsSome -> []
                | false, _ ->
                    issues.Add "result.content was missing"
                    []
                | true, _ ->
                    issues.Add "result.content was not an array"
                    []

            for item in contentItems do
                match item.TryGetProperty "type" with
                | true, ty when ty.ValueKind = JsonValueKind.String ->
                    match ty.GetString() with
                    | "text" ->
                        match item.TryGetProperty "text" with
                        | true, txt when txt.ValueKind = JsonValueKind.String -> parts.Add(Text(txt.GetString()))
                        | _ -> issues.Add "a text item had no string text"
                    | "image" ->
                        match item.TryGetProperty "data", item.TryGetProperty "mimeType" with
                        | (true, d), (true, mt) when
                            d.ValueKind = JsonValueKind.String && mt.ValueKind = JsonValueKind.String
                            ->
                            match decodeImage "an image" (mt.GetString()) (d.GetString()) with
                            | Ok bytes ->
                                let! ref = blobs.put (mt.GetString()) bytes
                                parts.Add(Image ref)
                            | Error issue -> issues.Add issue
                        | _ -> issues.Add "an image item lacked data or mimeType"
                    | kind -> issues.Add("unsupported MCP content type: " + kind)
                | _ -> issues.Add "an MCP content item had no string type"
            // Some servers (e.g. the Codex MCP server) return machine-readable fields — a thread / session id to
            // continue the conversation, structured results — ONLY in `structuredContent`, not in `content`. Surface
            // it as a text part (bounded) so the model can read those fields; without this they'd be silently dropped.
            match structuredContent with
            | Some sc ->
                let separator = if parts.Count = 0 then "" else "\n"
                parts.Add(Text(separator + sc.GetRawText()))
            | None -> ()

            if issues.Count > 0 then
                return
                    Uncertain
                        { stage = ResponseReceived
                          code = "mcp_result_not_ingested"
                          detail = String.concat "; " issues
                          evidence = None }
            else
                return
                    ToolOutcome.returned (
                        if parts.Count = 0 then
                            [ Text "(no content)" ]
                        else
                            List.ofSeq parts
                    )
        }

    // ---- mounting ----

    // A registry entry: a namespaced tool name + its (schema, handler).
    type Entry = string * ToolRegistry.Entry

    // A tool-call handler bound to a connected client + the server-side tool name.
    let private callHandler (blobs: BlobStore) (c: Client) (toolName: string) arguments =
        task {
            let! res =
                c.call
                    "tools/call"
                    {| name = toolName
                       arguments = arguments |}

            return! resultToOutcome blobs res
        }

    let private observeRpcCompletion handler request (_: EffectAttempt) =
        task {
            try
                let! outcome = handler request

                // A completed JSON-RPC response closes this adapter invocation. Work that the remote endpoint accepted
                // into its own lifecycle is external state, not another hidden dispatch.
                return ProvenStopped outcome
            with :? SessionExpiredException as error ->
                // Streamable HTTP defines this 404 as rejection after the server terminated the session. No MCP method
                // was left running, so clear the barrier without fabricating a result or retrying the request.
                return
                    ProvenStopped(
                        Uncertain
                            { stage = ResponseReceived
                              code = "mcp_session_expired"
                              detail = error.Message
                              evidence = None }
                    )
        }

    let private reconcileRpc (_: EffectAttempt) =
        Task.FromResult(StillUnknown "the MCP endpoint supplied no call-linked reconciliation evidence")

    let private preflightRpc parse handler args : Result<PreparedEffectInvocation, ToolRefusal> =
        match parse args with
        | Error detail ->
            Error
                { code = "invalid_args"
                  detail = detail }
        | Ok request -> Ok(observeRpcCompletion handler request)

    let private effectfulRpc implementationId definition preflight =
        ToolRegistry.effectfulWith implementationId definition preflight reconcileRpc

    // ---- resources + prompts (each a dual-mode tool: {} → list; typed args → read/get) ----

    type private ResourceRequest =
        | ListResources
        | ReadResource of uri: string

    type private PromptRequest =
        | ListPrompts
        | GetPrompt of name: string * arguments: JsonElement option

    let private parseRequestObject (label: string) (ToolArgs raw) parse =
        match MachineJson.parseObject (label + " arguments") raw with
        | Ok root -> parse root
        | Error reason -> Error reason

    let private parseResourceRequest args =
        parseRequestObject "MCP resource" args (fun root ->
            let fields = root.EnumerateObject() |> Seq.toList

            match fields with
            | [] -> Ok ListResources
            | [ field ] when field.Name = "uri" && field.Value.ValueKind = JsonValueKind.String ->
                let uri = field.Value.GetString()

                if String.IsNullOrWhiteSpace uri then
                    Error "MCP resource uri must be non-blank"
                else
                    Ok(ReadResource uri)
            | _ -> Error "MCP resource arguments must be {} or {\"uri\": <non-blank string>}")

    let private parsePromptRequest args =
        parseRequestObject "MCP prompt" args (fun root ->
            let fields = root.EnumerateObject() |> Seq.toList

            if List.isEmpty fields then
                Ok ListPrompts
            elif
                fields
                |> List.exists (fun field -> field.Name <> "name" && field.Name <> "arguments")
            then
                Error "MCP prompt arguments contain an unknown field"
            else
                match root.TryGetProperty "name" with
                | true, nameValue when nameValue.ValueKind = JsonValueKind.String ->
                    let name = nameValue.GetString()

                    if String.IsNullOrWhiteSpace name then
                        Error "MCP prompt name must be non-blank"
                    else
                        match root.TryGetProperty "arguments" with
                        | false, _ -> Ok(GetPrompt(name, None))
                        | true, arguments when arguments.ValueKind = JsonValueKind.Object ->
                            if
                                arguments.EnumerateObject()
                                |> Seq.forall (fun property -> property.Value.ValueKind = JsonValueKind.String)
                            then
                                Ok(GetPrompt(name, Some(arguments.Clone())))
                            else
                                Error "MCP prompt argument values must be strings"
                        | true, _ -> Error "MCP prompt arguments.arguments must be a JSON object"
                | _ -> Error "MCP prompt arguments must be {} or contain a non-blank string name")

    let private strElem (el: JsonElement) (name: string) : string =
        match el.TryGetProperty name with
        | true, v when v.ValueKind = JsonValueKind.String -> v.GetString()
        | _ -> ""

    let private listItemsOutcome (items: JsonElement list) (fmt: JsonElement -> string) : ToolOutcome =
        ToolOutcome.returned
            [ Text(
                  if List.isEmpty items then
                      "(none)"
                  else
                      items |> List.map fmt |> String.concat "\n"
              ) ]

    let private nextCursor methodName (res: JsonElement) =
        match res.TryGetProperty "nextCursor" with
        | false, _ -> None
        | true, cursor when cursor.ValueKind = JsonValueKind.String -> Some(cursor.GetString())
        | true, _ -> invalidOp (sprintf "mcp %s response nextCursor must be a string" methodName)

    [<Literal>]
    let private maxListPages = 256

    [<Literal>]
    let private maxListItems = 4096

    let private cursorForError (cursor: string) =
        if Format.scalarCount cursor > 80 then
            Format.prefixScalars 80 cursor + "..."
        else
            cursor

    let private listAll (c: Client) (methodName: string) (arrName: string) : Task<JsonElement list> =
        task {
            let items = ResizeArray<JsonElement>()
            let mutable cursor = None
            let mutable seenCursors = Set.empty<string>
            let mutable pages = 0
            let mutable go = true

            while go do
                if pages >= maxListPages then
                    failwithf "mcp %s pagination exceeded %d pages" methodName maxListPages

                let params' =
                    match cursor with
                    | None -> emptyObj
                    | Some cur ->
                        // `cursor` was proven unseen at receive time below before being adopted.
                        seenCursors <- Set.add cur seenCursors
                        box {| cursor = cur |}

                pages <- pages + 1

                let! res = c.call methodName params'

                if res.ValueKind <> JsonValueKind.Object then
                    invalidOp (sprintf "mcp %s result must be a JSON object" methodName)

                match res.TryGetProperty arrName with
                | true, arr when arr.ValueKind = JsonValueKind.Array ->
                    for x in arr.EnumerateArray() do
                        if items.Count >= maxListItems then
                            failwithf "mcp %s pagination exceeded %d items" methodName maxListItems

                        items.Add(x.Clone())
                | false, _ -> invalidOp (sprintf "mcp %s response is missing array '%s'" methodName arrName)
                | true, _ -> invalidOp (sprintf "mcp %s response field '%s' must be an array" methodName arrName)

                match nextCursor methodName res with
                | Some cur when Set.contains cur seenCursors ->
                    failwithf "mcp %s pagination repeated cursor '%s'" methodName (cursorForError cur)
                | Some cur -> cursor <- Some cur
                | None -> go <- false

            return List.ofSeq items
        }

    // resources/read → complete text or a bounded native image. Unsupported/malformed/oversized binary is Uncertain.
    let private contentsToOutcome (blobs: BlobStore) (res: JsonElement) : Task<ToolOutcome> =
        task {
            if res.ValueKind <> JsonValueKind.Object then
                invalidOp "mcp resources/read result must be a JSON object"

            let items =
                match res.TryGetProperty "contents" with
                | true, arr when arr.ValueKind = JsonValueKind.Array -> [ for x in arr.EnumerateArray() -> x ]
                | false, _ -> invalidOp "mcp resources/read response is missing array 'contents'"
                | true, _ -> invalidOp "mcp resources/read response field 'contents' must be an array"

            let parts = ResizeArray<ContentPart>()
            let issues = ResizeArray<string>()

            for it in items do
                match it.TryGetProperty "text" with
                | true, t when t.ValueKind = JsonValueKind.String -> parts.Add(Text(t.GetString()))
                | _ ->
                    match it.TryGetProperty "blob", it.TryGetProperty "mimeType" with
                    | (true, b), (true, mt) when
                        b.ValueKind = JsonValueKind.String && mt.ValueKind = JsonValueKind.String
                        ->
                        match decodeImage "a binary resource" (mt.GetString()) (b.GetString()) with
                        | Ok bytes ->
                            let! ref = blobs.put (mt.GetString()) bytes
                            parts.Add(Image ref)
                        | Error issue -> issues.Add issue
                    | _ -> issues.Add "a resource item was neither text nor a typed blob"

            if issues.Count > 0 then
                return
                    Uncertain
                        { stage = ResponseReceived
                          code = "mcp_resource_not_ingested"
                          detail = String.concat "; " issues
                          evidence = None }
            else
                return
                    ToolOutcome.returned (
                        if parts.Count = 0 then
                            [ Text "(empty resource)" ]
                        else
                            List.ofSeq parts
                    )
        }

    // prompts/get → its `messages` flattened to attributed text (role: text).
    let private promptOutcome (res: JsonElement) : ToolOutcome =
        if res.ValueKind <> JsonValueKind.Object then
            invalidOp "mcp prompts/get result must be a JSON object"

        let msgs =
            match res.TryGetProperty "messages" with
            | true, arr when arr.ValueKind = JsonValueKind.Array -> [ for m in arr.EnumerateArray() -> m ]
            | false, _ -> invalidOp "mcp prompts/get response is missing array 'messages'"
            | true, _ -> invalidOp "mcp prompts/get response field 'messages' must be an array"

        let line (m: JsonElement) =
            let role = strElem m "role"

            let text =
                match m.TryGetProperty "content" with
                | true, c when c.ValueKind = JsonValueKind.Object ->
                    match c.TryGetProperty "text" with
                    | true, t when t.ValueKind = JsonValueKind.String -> t.GetString()
                    | _ -> c.GetRawText()
                | true, c -> c.GetRawText()
                | _ -> ""

            (if role = "" then "" else role + ": ") + text

        ToolOutcome.returned
            [ Text(
                  if List.isEmpty msgs then
                      "(empty prompt)"
                  else
                      msgs |> List.map line |> String.concat "\n"
              ) ]

    // `<prefix>_resource`: no arg → resources/list; {uri} → resources/read.
    let private resourceHandler (blobs: BlobStore) (c: Client) request =
        task {
            match request with
            | ListResources ->
                let! items = listAll c "resources/list" "resources"

                return
                    listItemsOutcome items (fun r ->
                        strElem r "uri"
                        + match strElem r "name" with
                          | "" -> ""
                          | n -> " — " + n)
            | ReadResource uri ->
                let! res = c.call "resources/read" {| uri = uri |}
                return! contentsToOutcome blobs res
        }

    // `<prefix>_prompt`: no arg → prompts/list; {name [, arguments]} → prompts/get.
    let private promptHandler (c: Client) request =
        task {
            match request with
            | ListPrompts ->
                let! items = listAll c "prompts/list" "prompts"

                return
                    listItemsOutcome items (fun p ->
                        strElem p "name"
                        + match strElem p "description" with
                          | "" -> ""
                          | d -> " — " + d)
            | GetPrompt(name, arguments) ->
                let! res =
                    c.call
                        "prompts/get"
                        {| name = name
                           arguments = arguments |> Option.map box |> Option.defaultValue emptyObj |}

                return promptOutcome res
        }

    // Initialize the connection, list the server's tools, and return one registry entry per tool — its name
    // namespaced as "<prefix>_<tool>" (so two servers' tools never collide), each proxying tools/call. The whole
    // handshake is bounded by `timeout` (so a broken server can't hang startup). A failed handshake disposes the
    // transport and preserves the concrete cause for the startup boundary to report; only a successful mount returns
    // a live Client.
    let private mountClient
        (blobs: BlobStore)
        (prefix: string)
        (timeout: TimeSpan)
        (c: Client)
        : Task<Entry list * Client> =
        task {
            // The composed name is a provider-wire value; a name outside the tool-name contract would fail every
            // later model attempt, so an unpublishable candidate rejects the mount here instead (I5).
            let namespaced (toolName: string) =
                let fullName = prefix + "_" + toolName

                if not (Format.isValidToolName fullName) then
                    invalidOp (
                        sprintf
                            "MCP tool name '%s' cannot be published: model-facing names must match [a-zA-Z0-9_-]{1,64}"
                            fullName
                    )

                fullName

            let handshake: Task<Entry list> =
                task {
                    let! initRes =
                        c.call
                            "initialize"
                            {| protocolVersion = protocolVersion
                               capabilities = emptyObj
                               clientInfo = {| name = "galatea"; version = "1" |} |}

                    let capabilities = validateInitializeResult initRes

                    do! c.notify "notifications/initialized" emptyObj

                    // Which optional capabilities the server advertises (resources / prompts).
                    let hasCap (name: string) =
                        capabilities.TryGetProperty(name) |> fst

                    let! toolEls =
                        if hasCap "tools" then
                            listAll c "tools/list" "tools"
                        else
                            Task.FromResult []

                    let toolEntries =
                        toolEls
                        |> List.map (fun el ->
                            let advertisedName =
                                if el.ValueKind = JsonValueKind.Object then
                                    match el.TryGetProperty "name" with
                                    | true, name when
                                        name.ValueKind = JsonValueKind.String
                                        && not (String.IsNullOrWhiteSpace(name.GetString()))
                                        ->
                                        Some(name.GetString())
                                    | _ -> None
                                else
                                    None

                            let declarationKind =
                                match advertisedName with
                                | Some name -> sprintf "MCP tool '%s_%s' declaration" prefix name
                                | None -> sprintf "MCP tool declaration under prefix '%s'" prefix

                            let declaration =
                                match MachineJson.parseObject declarationKind (el.GetRawText()) with
                                | Ok value -> value
                                | Error reason -> invalidOp reason

                            let toolName =
                                match declaration.TryGetProperty "name" with
                                | true, n when
                                    n.ValueKind = JsonValueKind.String
                                    && not (String.IsNullOrWhiteSpace(n.GetString()))
                                    ->
                                    n.GetString()
                                | _ ->
                                    invalidOp (
                                        sprintf "MCP prefix '%s' advertised a tool without a non-blank name" prefix
                                    )

                            let fullName = namespaced toolName

                            let desc =
                                match declaration.TryGetProperty "description" with
                                | true, d when d.ValueKind = JsonValueKind.String -> d.GetString()
                                | false, _ -> toolName
                                | true, _ -> invalidOp (sprintf "MCP tool '%s' description must be a string" fullName)

                            // inputSchema is the model-visible contract, not optional decoration. The complete
                            // declaration was already checked recursively, so retain its exact schema bytes.
                            let schema =
                                match declaration.TryGetProperty "inputSchema" with
                                | false, _ -> invalidOp (sprintf "MCP tool '%s' is missing inputSchema" fullName)
                                | true, value when value.ValueKind = JsonValueKind.Object -> Some(value.GetRawText())
                                | true, _ ->
                                    invalidOp (sprintf "MCP tool '%s' inputSchema must be a JSON object" fullName)

                            fullName,
                            effectfulRpc
                                (sprintf "mcp/%s/%s/tool/%s:v1" protocolVersion prefix toolName)
                                { tool = ToolName fullName
                                  description = desc
                                  schema = schema }
                                (preflightRpc parseArguments (callHandler blobs c toolName)))
                    // resources / prompts: one dual-mode tool each, added only if the server advertised the MCP capability
                    let resourceEntries =
                        if hasCap "resources" then
                            [ (namespaced "resource",
                               effectfulRpc
                                   (sprintf "mcp/%s/%s/resources:v1" protocolVersion prefix)
                                   { tool = ToolName(namespaced "resource")
                                     description =
                                       "This server's resources. Use {} to list them (uri — name), or provide a uri to read one."
                                     schema =
                                       Some
                                           """{"oneOf":[{"type":"object","properties":{},"additionalProperties":false},{"type":"object","properties":{"uri":{"type":"string","pattern":"\\S"}},"required":["uri"],"additionalProperties":false}]}""" }
                                   (preflightRpc parseResourceRequest (resourceHandler blobs c))) ]
                        else
                            []

                    let promptEntries =
                        if hasCap "prompts" then
                            [ (namespaced "prompt",
                               effectfulRpc
                                   (sprintf "mcp/%s/%s/prompts:v1" protocolVersion prefix)
                                   { tool = ToolName(namespaced "prompt")
                                     description =
                                       "This server's prompts. Use {} to list them (name — description), or provide a name and optional arguments object to get one."
                                     schema =
                                       Some
                                           """{"oneOf":[{"type":"object","properties":{},"additionalProperties":false},{"type":"object","properties":{"name":{"type":"string","pattern":"\\S"},"arguments":{"type":"object","additionalProperties":{"type":"string"}}},"required":["name"],"additionalProperties":false}]}""" }
                                   (preflightRpc parsePromptRequest (promptHandler c))) ]
                        else
                            []

                    return toolEntries @ resourceEntries @ promptEntries
                }

            try
                let! entries = handshake.WaitAsync timeout
                return entries, c
            with error ->
                let original = ExceptionDispatchInfo.Capture error

                handshake.ContinueWith(
                    (fun (h: Task<Entry list>) -> h.Exception |> ignore),
                    TaskContinuationOptions.OnlyOnFaulted
                )
                |> ignore // observe a handshake abandoned by the timeout

                try
                    c.dispose () // kill the process → the reader ends and the abandoned handshake errors on transport close
                with _ ->
                    () // cleanup cannot replace the concrete handshake failure reported by the startup boundary

                original.Throw()
                return Unchecked.defaultof<Entry list * Client>
        }

    let mount
        (blobs: BlobStore)
        (prefix: string)
        (timeout: TimeSpan)
        (callTimeout: TimeSpan)
        (transport: Transport)
        : Task<Entry list * Client> =
        mountClient blobs prefix timeout (connect callTimeout transport)

    let mountHttp
        (blobs: BlobStore)
        (prefix: string)
        (timeout: TimeSpan)
        (callTimeout: TimeSpan)
        (maxResponseBytes: int)
        (url: string)
        : Task<Entry list * Client> =
        mountClient blobs prefix timeout (connectHttp callTimeout maxResponseBytes url)
