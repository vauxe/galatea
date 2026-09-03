namespace Galatea.Mcp

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

// A reusable Model Context Protocol (MCP) server over stdio: newline-delimited JSON-RPC 2.0, one message per line on
// stdin/stdout, diagnostics on stderr only. It speaks exactly the subset Galatea's MCP client drives — initialize,
// notifications/initialized, tools/list, tools/call, ping — so any server written with it mounts as external tools with
// zero client change. This lives outside src/ and references no core: it is an external adapter the owner runs and trusts,
// not part of the core runtime.
module Server =

    [<Literal>]
    let MaxMessageBytes = 16_777_216

    // A content part of a tool result. Text is the common case; Image carries a base64 payload + mime for a native
    // image part (the client decodes it through its blob-reader port).
    type Part =
        | Text of string
        | Image of mime: string * data: string

    // One tool the server offers. `run` receives the call's `arguments` object (an empty object if the caller sent
    // none) and returns the content parts to surface. Raising signals the tool's OWN failure: the loop maps it to an
    // `isError` result (honest and attributed), never a fabricated success and never a transport-level error.
    type Tool =
        { name: string
          description: string
          inputSchema: objnull // a JSON Schema object for the arguments
          run: JsonElement -> CancellationToken -> Task<Part list> }

    // This exception bypasses an ordinary MCP isError result when cleanup cannot prove that external work stopped.
    // The parent records the call outcome as unknown.
    type IndeterminateExecution(message: string, inner: exn) =
        inherit Exception(message, inner)

    [<Literal>]
    let private ProtocolVersion = "2025-11-25"

    type private Lifecycle =
        | PreInit
        | AwaitingInitialized
        | Running

    type private Inbound =
        | Request of id: JsonElement * method: string * params': JsonElement option
        | Notification of method: string * params': JsonElement option
        | Response
        | InvalidRequest of id: JsonElement option
        | ParseError

    type private ActiveCall =
        { id: string
          cancellation: CancellationTokenSource
          running: Task }

    let private isIntegerRequestId (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Number then
            false
        else
            let raw = value.GetRawText()
            let start = if raw[0] = '-' then 1 else 0
            start < raw.Length && (raw.Substring(start) |> Seq.forall Char.IsAsciiDigit)

    let private emptyObj: objnull = Dictionary<string, objnull>() // serializes to {}
    let private emptyArgsDoc = JsonDocument.Parse "{}" // held so its RootElement (below) stays valid for the process's life
    let private emptyArgs = emptyArgsDoc.RootElement // a stable empty arguments element

    let private boundedLines (stream: Stream) =
        let utf8 = UTF8Encoding(false, true)
        let readBuffer = Array.zeroCreate<byte> 8192
        let mutable readOffset = 0
        let mutable readCount = 0

        fun () ->
            task {
                use value = new MemoryStream 4096
                let mutable complete = false
                let mutable eof = false

                while not complete && not eof do
                    if readOffset = readCount then
                        let! count = stream.ReadAsync(readBuffer.AsMemory(0, readBuffer.Length))
                        readOffset <- 0
                        readCount <- count
                        eof <- count = 0

                    if readOffset < readCount then
                        let mutable newline = readOffset

                        while newline < readCount && readBuffer.[newline] <> byte '\n' do
                            newline <- newline + 1

                        let segmentLength = newline - readOffset

                        if value.Length + int64 segmentLength > int64 MaxMessageBytes then
                            raise (InvalidDataException "MCP message exceeds 16777216 bytes")

                        value.Write(readBuffer, readOffset, segmentLength)

                        if newline < readCount then
                            readOffset <- newline + 1
                            complete <- true
                        else
                            readOffset <- readCount

                if eof && value.Length = 0L then
                    return None
                else
                    let bytes = value.GetBuffer()
                    let mutable length = int value.Length

                    if length > 0 && bytes.[length - 1] = byte '\r' then
                        length <- length - 1

                    try
                        return Some(utf8.GetString(bytes, 0, length))
                    with :? DecoderFallbackException as error ->
                        return raise (InvalidDataException("MCP message is not valid UTF-8", error))
            }

    let private partObj (part: Part) : objnull =
        match part with
        | Text s -> box {| ``type`` = "text"; text = s |}
        | Image(mime, data) ->
            box
                {| ``type`` = "image"
                   data = data
                   mimeType = mime |}

    // Run the server loop until stdin closes (the client disposed us). Returns when the input stream ends.
    let serve (serverName: string) (tools: Tool list) : Task<unit> =
        task {
            // UTF-8 (no BOM) streams; '\n'-terminated lines; one JSON-RPC message per line. Nothing else may touch
            // stdout — all diagnostics go to stderr — or the framing breaks.
            let utf8 = UTF8Encoding(false, true)
            let stdout = new StreamWriter(Console.OpenStandardOutput(), utf8)
            stdout.NewLine <- "\n"
            stdout.AutoFlush <- true
            let readLine = boundedLines (Console.OpenStandardInput())
            let writeGate = new SemaphoreSlim(1, 1) // detached call completion can overlap a read-loop response
            let handlerGate = new SemaphoreSlim(1, 1) // one active tool execution; overlapping calls fail instead of queueing
            let byName = tools |> List.map (fun t -> t.name, t) |> dict

            let toolsPayload =
                box
                    {| tools =
                        [| for tool in tools ->
                               box
                                   {| name = tool.name
                                      description = tool.description
                                      inputSchema = tool.inputSchema |} |] |}

            let writeLine (line: string) : Task<unit> =
                task {
                    if utf8.GetByteCount line > MaxMessageBytes then
                        raise (InvalidDataException "MCP message exceeds 16777216 bytes")

                    do! writeGate.WaitAsync()

                    try
                        do! stdout.WriteLineAsync line
                    finally
                        writeGate.Release() |> ignore
                }

            let responseLine (id: objnull) (key: string) (payload: objnull) =
                let m = Dictionary<string, objnull>()
                m["jsonrpc"] <- "2.0"
                m["id"] <- id
                m[key] <- payload
                JsonSerializer.Serialize m

            let responseLimitError =
                box
                    {| code = -32603
                       message = "response exceeds MCP limit" |}

            let correlatedResponseFits (idEl: JsonElement) =
                responseLine (box idEl) "error" responseLimitError
                |> utf8.GetByteCount
                |> fun count -> count <= MaxMessageBytes

            // Serialize before writing. If a tool result fits the capture bound but its JSON wrapper does not, answer the
            // correlated request with a small protocol error instead of leaving the client to time out.
            let respondValue (id: objnull) (key: string) (payload: objnull) : Task<unit> =
                let line = responseLine id key payload

                if utf8.GetByteCount line <= MaxMessageBytes then
                    writeLine line
                else
                    writeLine (responseLine id "error" responseLimitError)

            let respond (idEl: JsonElement) key payload = respondValue (box idEl) key payload

            let resultOf idEl payload = respond idEl "result" payload

            let errorOf idEl code message =
                respond idEl "error" (box {| code = code; message = message |})

            let nullError code message =
                respondValue null "error" (box {| code = code; message = message |})

            let isErrorText (text: string) : objnull =
                box
                    {| content = [| box {| ``type`` = "text"; text = text |} |]
                       isError = true |}

            let mutable lifecycle = PreInit
            let activeSync = obj ()
            let mutable activeCall: ActiveCall option = None

            let jsonString (value: JsonElement) =
                value.GetString()
                |> Option.ofObj
                |> Option.defaultWith (fun () -> invalidOp "JSON string value was null")

            let requestIdKey (idEl: JsonElement) =
                match idEl.ValueKind with
                | JsonValueKind.String -> "s:" + jsonString idEl
                | JsonValueKind.Number -> "n:" + idEl.GetRawText()
                | _ -> invalidArg (nameof idEl) "JSON-RPC request id must be a string or number"

            let cancelRequest (paramsEl: JsonElement option) =
                match paramsEl with
                | Some value when value.ValueKind = JsonValueKind.Object ->
                    match value.TryGetProperty "requestId" with
                    | true, requestId when
                        requestId.ValueKind = JsonValueKind.String
                        || requestId.ValueKind = JsonValueKind.Number
                        ->
                        let cancellation =
                            lock activeSync (fun () ->
                                match activeCall with
                                | Some active when active.id = requestIdKey requestId -> Some active.cancellation
                                | _ -> None)

                        cancellation |> Option.iter (fun value -> value.Cancel())
                    | _ -> ()
                | _ -> ()

            // Handle one request (id present). Only tools/call runs detached; lifecycle transitions stay on the read loop.
            let handle
                (idEl: JsonElement)
                (method: string)
                (paramsEl: JsonElement option)
                (ct: CancellationToken)
                (beforeResponse: unit -> unit)
                : Task<unit> =
                let respondResult payload =
                    beforeResponse ()
                    resultOf idEl payload

                let respondError code message =
                    beforeResponse ()
                    errorOf idEl code message

                task {
                    match method, lifecycle with
                    | "initialize", PreInit ->
                        match paramsEl with
                        | Some p when p.ValueKind = JsonValueKind.Object ->
                            let requiredString (parent: JsonElement) (name: string) =
                                match parent.TryGetProperty name with
                                | true, value when value.ValueKind = JsonValueKind.String -> true
                                | _ -> false

                            let objectProperty (name: string) =
                                match p.TryGetProperty name with
                                | true, value when value.ValueKind = JsonValueKind.Object -> Some value
                                | _ -> None

                            match
                                requiredString p "protocolVersion",
                                objectProperty "capabilities",
                                objectProperty "clientInfo"
                            with
                            | true, Some _, Some clientInfo when
                                requiredString clientInfo "name" && requiredString clientInfo "version"
                                ->
                                lifecycle <- AwaitingInitialized

                                do!
                                    respondResult (
                                        box
                                            {| protocolVersion = ProtocolVersion
                                               capabilities = {| tools = emptyObj |}
                                               serverInfo = {| name = serverName; version = "1" |} |}
                                    )
                            | _ ->
                                do!
                                    respondError
                                        -32602
                                        "initialize requires protocolVersion, capabilities, and clientInfo"
                        | _ -> do! respondError -32602 "initialize params must be an object"
                    | "initialize", _ -> do! respondError -32600 "server is already initialized"
                    | "ping", AwaitingInitialized
                    | "ping", Running ->
                        match paramsEl with
                        | None -> do! respondResult emptyObj
                        | Some value when value.ValueKind = JsonValueKind.Object -> do! respondResult emptyObj
                        | _ -> do! respondError -32602 "ping params must be an object"
                    | _, PreInit
                    | _, AwaitingInitialized -> do! respondError -32600 "server is not initialized"
                    | "tools/list", Running ->
                        match paramsEl with
                        | None -> do! respondResult toolsPayload
                        | Some value when value.ValueKind = JsonValueKind.Object -> do! respondResult toolsPayload
                        | _ -> do! respondError -32602 "tools/list params must be an object"
                    | "tools/call", Running ->
                        match paramsEl with
                        | Some p when p.ValueKind = JsonValueKind.Object ->
                            let name =
                                match p.TryGetProperty "name" with
                                | true, value when
                                    value.ValueKind = JsonValueKind.String
                                    && not (String.IsNullOrWhiteSpace(value.GetString()))
                                    ->
                                    Some(jsonString value)
                                | _ -> None

                            let arguments =
                                match p.TryGetProperty "arguments" with
                                | false, _ -> Some emptyArgs
                                | true, value when value.ValueKind = JsonValueKind.Object -> Some value
                                | _ -> None

                            match name, arguments with
                            | None, _ -> do! respondError -32602 "tools/call requires a non-blank name"
                            | _, None -> do! respondError -32602 "tools/call arguments must be an object"
                            | Some name, Some argsEl ->
                                match byName.TryGetValue name with
                                | false, _ -> do! respondError -32602 (sprintf "unknown tool '%s'" name)
                                | true, tool ->
                                    let! payload =
                                        task {
                                            try
                                                let! parts = tool.run argsEl ct

                                                return
                                                    box
                                                        {| content = parts |> List.map partObj |> List.toArray
                                                           isError = false |}
                                            with
                                            | :? IndeterminateExecution as error -> return raise error
                                            | :? OperationCanceledException when ct.IsCancellationRequested ->
                                                return raise (OperationCanceledException ct)
                                            | ex -> return isErrorText ex.Message
                                        }

                                    do! respondResult payload
                        | _ -> do! respondError -32602 "tools/call params must be an object"
                    | other, Running -> do! respondError -32601 (sprintf "method not found: %s" other)
                }

            let decode (line: string) =
                try
                    use document = JsonDocument.Parse line
                    let root = document.RootElement

                    if root.ValueKind <> JsonValueKind.Object then
                        InvalidRequest None
                    else
                        let id, idIsValid =
                            match root.TryGetProperty "id" with
                            | false, _ -> None, true
                            | true, value when value.ValueKind = JsonValueKind.String || isIntegerRequestId value ->
                                Some(value.Clone()), true
                            | _ -> None, false

                        let hasMethod = root.TryGetProperty("method") |> fst

                        let method =
                            match root.TryGetProperty "method" with
                            | true, value when value.ValueKind = JsonValueKind.String -> Some(jsonString value)
                            | _ -> None

                        let jsonRpcIsValid =
                            match root.TryGetProperty "jsonrpc" with
                            | true, value when value.ValueKind = JsonValueKind.String -> value.GetString() = "2.0"
                            | _ -> false

                        let isResponse =
                            root.TryGetProperty("result") |> fst || root.TryGetProperty("error") |> fst

                        if isResponse && not hasMethod && jsonRpcIsValid then
                            Response
                        elif not idIsValid || method.IsNone || not jsonRpcIsValid || isResponse then
                            InvalidRequest(if idIsValid then id else None)
                        else
                            let paramsEl =
                                match root.TryGetProperty "params" with
                                | true, value -> Some(value.Clone())
                                | _ -> None

                            match id with
                            | Some requestId -> Request(requestId, method.Value, paramsEl)
                            | None -> Notification(method.Value, paramsEl)
                with :? JsonException ->
                    ParseError

            // Read loop: one message per line. Exactly one detached tools/call may execute tool work at a time; every
            // representable request id receives a result or protocol error, while notifications remain one-way.
            try
                let mutable go = true

                while go do
                    match! readLine () with
                    | None -> go <- false // stdin closed → exit
                    | Some line when String.IsNullOrWhiteSpace line -> ()
                    | Some line ->
                        match decode line with
                        | ParseError -> do! nullError -32700 "parse error"
                        | Response -> ()
                        | InvalidRequest(Some idEl) when not (correlatedResponseFits idEl) -> go <- false
                        | InvalidRequest(Some idEl) -> do! errorOf idEl -32600 "invalid request"
                        | InvalidRequest None -> do! nullError -32600 "invalid request"
                        | Notification("notifications/initialized", paramsEl) when
                            lifecycle = AwaitingInitialized
                            && (paramsEl.IsNone
                                || paramsEl |> Option.exists (fun value -> value.ValueKind = JsonValueKind.Object))
                            ->
                            lifecycle <- Running
                        | Notification("notifications/cancelled", paramsEl) -> cancelRequest paramsEl
                        | Notification _ -> ()
                        | Request(idEl, _, _) when not (correlatedResponseFits idEl) -> go <- false
                        | Request(idEl, "tools/call", paramsEl) when lifecycle = Running ->
                            if handlerGate.Wait 0 then
                                let cancellation = new CancellationTokenSource()

                                let start =
                                    TaskCompletionSource<unit> TaskCreationOptions.RunContinuationsAsynchronously

                                let mutable completed = 0

                                // Make call completion visible before publishing its response. A client may issue the
                                // next sequential call as soon as it reads that response; retaining the gate until
                                // afterward would incorrectly reject that call as concurrent.
                                let complete () =
                                    if Interlocked.Exchange(&completed, 1) = 0 then
                                        lock activeSync (fun () ->
                                            match activeCall with
                                            | Some active when obj.ReferenceEquals(active.cancellation, cancellation) ->
                                                activeCall <- None
                                            | _ -> ())

                                        handlerGate.Release() |> ignore

                                // A start gate makes publication of the active call atomic with starting its hot task.
                                let running =
                                    task {
                                        do! start.Task

                                        try
                                            try
                                                do! handle idEl "tools/call" paramsEl cancellation.Token complete
                                            with
                                            | :? OperationCanceledException when cancellation.IsCancellationRequested ->
                                                ()
                                            | error ->
                                                complete ()
                                                do! errorOf idEl -32603 error.Message
                                        finally
                                            complete ()
                                            cancellation.Dispose()
                                    }

                                lock activeSync (fun () ->
                                    activeCall <-
                                        Some
                                            { id = requestIdKey idEl
                                              cancellation = cancellation
                                              running = running :> Task })

                                start.TrySetResult() |> ignore
                                running |> ignore
                            else
                                do! errorOf idEl -32000 "server busy"
                        | Request(idEl, method, paramsEl) ->
                            do! handle idEl method paramsEl CancellationToken.None ignore
            with
            | :? IOException
            | :? ObjectDisposedException -> () // the stdio transport closed; semantic or protocol defects still fail the process

            let active = lock activeSync (fun () -> activeCall)

            match active with
            | Some active ->
                active.cancellation.Cancel()
                do! active.running
            | None -> ()
        }
