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
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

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

    let connect (callTimeout: TimeSpan) (t: McpTransport) : McpClient =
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
