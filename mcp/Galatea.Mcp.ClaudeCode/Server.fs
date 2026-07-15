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
    // image part (the client decodes it through its BlobStore port).
    type Part =
        | Text of string
        | Image of mime: string * data: string

    // One tool the server offers. `run` receives the call's `arguments` object (an empty object if the caller sent
    // none) and returns the content parts to surface. Raising signals the tool's OWN failure: the loop maps it to an
    // `isError` result (honest and attributed), never a fabricated success and never a transport-level error.
    type Tool =
        { name: string
          description: string
          inputSchema: obj // a JSON Schema object for the arguments
          run: JsonElement -> Task<Part list> }

    [<Literal>]
    let private ProtocolVersion = "2025-11-25" // current stable; only the fallback — initialize echoes the client's requested version

    let private emptyObj: obj = Dictionary<string, obj>() // serializes to {}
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

    let private partObj (part: Part) : obj =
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
            let handlerGate = new SemaphoreSlim(1, 1) // one active tools/call; additional calls fail instead of queueing
            let byName = tools |> List.map (fun t -> t.name, t) |> dict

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

            // echo the request's id back with its EXACT JSON type (JsonElement serializes as its own value), + result/error
            let respond (idEl: JsonElement) (key: string) (payload: obj) : Task<unit> =
                let m = Dictionary<string, obj>()
                m["jsonrpc"] <- "2.0"
                m["id"] <- box idEl
                m[key] <- payload
                writeLine (JsonSerializer.Serialize m)

            let resultOf idEl payload = respond idEl "result" payload

            let errorOf idEl code message =
                respond idEl "error" (box {| code = code; message = message |})

            let isErrorText (text: string) : obj =
                box
                    {| content = [| box {| ``type`` = "text"; text = text |} |]
                       isError = true |}

            // Handle one request (id present). Runs detached from the read loop so a long tool call can't stall it; the
            // client matches responses to requests by id, so out-of-order completion is fine.
            let handle (idEl: JsonElement) (method: string) (paramsEl: JsonElement option) : Task<unit> =
                task {
                    match method with
                    | "initialize" ->
                        // Echo the client's requested protocol version when it sent one — the spec says a server that
                        // supports the requested version MUST respond with the same one, and we speak only the
                        // version-agnostic stable core (initialize / tools/list / tools/call / ping). Fall back to our
                        // default otherwise. (This is what the Codex MCP server does.)
                        let ver =
                            match paramsEl with
                            | Some p ->
                                match p.TryGetProperty "protocolVersion" with
                                | true, v when v.ValueKind = JsonValueKind.String -> v.GetString()
                                | _ -> ProtocolVersion
                            | None -> ProtocolVersion

                        do!
                            resultOf
                                idEl
                                (box
                                    {| protocolVersion = ver
                                       capabilities = {| tools = emptyObj |}
                                       serverInfo = {| name = serverName; version = "1" |} |})
                    | "ping" -> do! resultOf idEl emptyObj
                    | "tools/list" ->
                        let arr =
                            [| for t in tools ->
                                   box
                                       {| name = t.name
                                          description = t.description
                                          inputSchema = t.inputSchema |} |]

                        do! resultOf idEl (box {| tools = arr |})
                    | "tools/call" ->
                        let name =
                            match paramsEl with
                            | Some p ->
                                match p.TryGetProperty "name" with
                                | true, n when n.ValueKind = JsonValueKind.String -> n.GetString()
                                | _ -> ""
                            | None -> ""

                        let argsEl =
                            match paramsEl with
                            | Some p ->
                                match p.TryGetProperty "arguments" with
                                | true, a when a.ValueKind = JsonValueKind.Object -> a
                                | _ -> emptyArgs
                            | None -> emptyArgs
                        // Compute the result payload FIRST (a tool's own failure → an isError payload), then write it
                        // exactly ONCE. Keeping the write outside the tool's try/with means a transport write error can't
                        // be misread as a tool error, and the same id can never get a second response.
                        let! payload =
                            task {
                                match byName.TryGetValue name with
                                | true, tool ->
                                    try
                                        let! parts = tool.run argsEl

                                        return
                                            box
                                                {| content = parts |> List.map partObj |> List.toArray
                                                   isError = false |}
                                    with ex ->
                                        return isErrorText ex.Message // attributed, untrusted — the model sees it, never a stall
                                | _ -> return isErrorText (sprintf "unknown tool '%s'" name)
                            }

                        do! resultOf idEl payload
                    | other -> do! errorOf idEl -32601 (sprintf "method not found: %s" other)
                }

            // Read loop: one message per line. A request (has id) is dispatched detached; a notification (no id, e.g.
            // notifications/initialized) needs no response; a malformed line is skipped — the loop never crashes.
            try
                let mutable go = true

                while go do
                    match! readLine () with
                    | None -> go <- false // stdin closed → exit
                    | Some line when String.IsNullOrWhiteSpace line -> ()
                    | Some line ->
                        let parsed =
                            try
                                use d = JsonDocument.Parse line
                                let root = d.RootElement

                                let method =
                                    match root.TryGetProperty "method" with
                                    | true, m when m.ValueKind = JsonValueKind.String -> Some(m.GetString())
                                    | _ -> None
                                // clone what we keep: the doc is disposed at the end of this scope
                                let idEl =
                                    match root.TryGetProperty "id" with
                                    | true, v -> Some(v.Clone())
                                    | _ -> None

                                let paramsEl =
                                    match root.TryGetProperty "params" with
                                    | true, p -> Some(p.Clone())
                                    | _ -> None

                                Some(method, idEl, paramsEl)
                            with _ ->
                                None

                        match parsed with
                        | Some(Some "tools/call", Some idEl, paramsEl) ->
                            if handlerGate.Wait 0 then
                                // Exactly one detached call keeps EOF responsive without allowing an unbounded task queue.
                                (task {
                                    try
                                        try
                                            do! handle idEl "tools/call" paramsEl
                                        with _ ->
                                            ()
                                    finally
                                        handlerGate.Release() |> ignore
                                })
                                |> ignore
                            else
                                do! errorOf idEl -32000 "server busy"
                        | Some(Some method, Some idEl, paramsEl) -> do! handle idEl method paramsEl
                        | _ -> () // a notification, or a line with no method — nothing to answer
            with _ ->
                () // stdin broke / was closed mid-read → end the loop and let the process exit
        }
