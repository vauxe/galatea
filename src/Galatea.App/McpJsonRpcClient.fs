namespace Galatea.App

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks

module internal McpJsonRpcClient =

    let internal emptyObj: obj = Dictionary<string, obj>() // serializes to {}

    // One JSON-RPC 2.0 envelope validator shared by both transports.
    type internal RpcMessage =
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

    let internal clientRequestResponse (id: JsonElement) (method: string) =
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

    let internal classifyRpcMessage (root: JsonElement) : RpcMessage =
        if root.ValueKind <> JsonValueKind.Object then
            raise (InvalidDataException "mcp message must be a JSON object")

        match root.TryGetProperty "jsonrpc" with
        | true, version when JsonValue.tryString version = Some "2.0" -> ()
        | _ -> raise (InvalidDataException "mcp message must declare jsonrpc 2.0")

        match root.TryGetProperty "method" with
        | true, methodElement when methodElement.ValueKind = JsonValueKind.String ->
            let method =
                JsonValue.stringOr
                    (fun () -> raise (InvalidDataException "mcp request method must not be null"))
                    methodElement

            if root.TryGetProperty("result") |> fst || root.TryGetProperty("error") |> fst then
                raise (InvalidDataException "mcp request or notification cannot contain result or error")

            match root.TryGetProperty "id" with
            | false, _ -> RpcUnrelated
            | true, id when id.ValueKind = JsonValueKind.String -> RpcServerRequest(id.Clone(), method)
            | true, id when isIntegerRequestId id -> RpcServerRequest(id.Clone(), method)
            | true, _ -> raise (InvalidDataException "mcp request id must be a string or integer")
        | true, _ -> raise (InvalidDataException "mcp request or notification method must be a string")
        | false, _ ->
            match root.TryGetProperty "id" with
            | true, idElement when isIntegerRequestId idElement ->
                match idElement.TryGetInt32() with
                | true, id ->
                    match root.TryGetProperty "error", root.TryGetProperty "result" with
                    | (true, error), (false, _) ->
                        // Bound protocol-error text just like successful content.
                        let raw = error.GetRawText()

                        let raw =
                            if UnicodeText.scalarCount raw > 2000 then
                                UnicodeText.prefixScalars 2000 raw + "… (truncated)"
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

    let connect (callTimeout: TimeSpan) (t: McpTransport) : McpClient =
        if callTimeout <= TimeSpan.Zero then
            invalidArg (nameof callTimeout) "MCP call timeout must be positive"

        let pending = ConcurrentDictionary<int, TaskCompletionSource<JsonElement>>()
        let mutable nextId = 0
        let mutable closeReason: exn option = None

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
        // Callers receive the reason their calls failed; a cleanup failure, such as a process that did not stop,
        // is an operator diagnostic and goes to the host log.
        let close (reason: exn) =
            if Interlocked.CompareExchange(&closeReason, Some reason, None) |> Option.isNone then
                try
                    t.dispose ()
                with cleanup ->
                    eprintfn "galatea: MCP transport cleanup failed: %s" cleanup.Message

                failAllPending reason
                closeCompleted.TrySetResult reason |> ignore
                reason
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

        reader |> ignore // Hot loop ends after transport disposal makes `receive` return None.

        let notify (method: string) (params': obj) : Task<unit> =
            match Volatile.Read(&closeReason) with
            | None ->
                t.send (
                    JsonSerializer.Serialize
                        {| jsonrpc = "2.0"
                           method = method
                           ``params`` = params' |}
                )
            | Some stopped -> Task.FromException<unit>(close stopped)

        let call (method: string) (params': obj) (cancellation: CancellationToken) : Task<JsonElement> =
            task {
                cancellation.ThrowIfCancellationRequested()
                let id = Interlocked.Increment(&nextId)

                if id <= 0 then
                    raise (close (InvalidOperationException "mcp request id space was exhausted"))

                let tcs =
                    TaskCompletionSource<JsonElement> TaskCreationOptions.RunContinuationsAsynchronously

                pending.[id] <- tcs
                // The deadline or caller cancellation ends only this call. Following the MCP base protocol, the client
                // stops waiting and sends `notifications/cancelled`; a late response has an unknown id and is ignored.
                // Disposed when the call resolves, so a normal response cancels the timer.
                use cts = CancellationTokenSource.CreateLinkedTokenSource cancellation

                use _evict =
                    cts.Token.Register(fun () ->
                        // Response dispatch and the deadline compete for ownership of this exact waiter.
                        match pending.TryRemove id with
                        | true, waiter ->
                            let reason: exn =
                                if cancellation.IsCancellationRequested then
                                    OperationCanceledException(
                                        sprintf "mcp call '%s' was cancelled" method,
                                        cancellation
                                    )
                                else
                                    TimeoutException(
                                        sprintf "mcp call '%s' timed out after %gs" method callTimeout.TotalSeconds
                                    )

                            if method <> "initialize" && Volatile.Read(&closeReason).IsNone then
                                (notify
                                    "notifications/cancelled"
                                    {| requestId = id
                                       reason = reason.Message |})
                                    .ContinueWith(
                                        (fun (failed: Task) -> failed.Exception |> ignore),
                                        TaskContinuationOptions.OnlyOnFaulted
                                    )
                                |> ignore

                            waiter.TrySetException reason |> ignore
                        | false, _ -> ())
                // re-check AFTER inserting: if the reader closed the transport in the window between our check and
                // the insert, fail this call now (failAllPending may have already passed our id) rather than awaiting
                // a response that will never come.
                match Volatile.Read(&closeReason) with
                | Some stopped ->
                    pending.TryRemove id |> ignore
                    tcs.TrySetException(close stopped) |> ignore
                | None ->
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
                            let reason =
                                st.Exception
                                |> Option.ofObj
                                |> Option.map _.GetBaseException()
                                |> Option.defaultWith (fun () -> Exception "mcp send failed")

                            close reason |> ignore),
                        TaskContinuationOptions.OnlyOnFaulted
                    )
                    |> ignore

                    cts.CancelAfter callTimeout

                return! tcs.Task
            }

        { call = call
          notify = notify
          isClosed = fun () -> Volatile.Read(&closeReason).IsSome
          dispose = fun () -> close (ObjectDisposedException "MCP client") |> ignore }
