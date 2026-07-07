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
// ZERO client change. This lives outside src/ and references no core: it is an external adapter the owner runs and trusts,
// not part of the core runtime. A second server in this directory reuses this module unchanged.
module Server =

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
            let stdout = new StreamWriter(Console.OpenStandardOutput(), UTF8Encoding(false))
            stdout.NewLine <- "\n"
            stdout.AutoFlush <- true
            let stdin = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8)
            let writeGate = new SemaphoreSlim(1, 1) // concurrent tool calls ⇒ serialize the non-thread-safe writer
            let byName = tools |> List.map (fun t -> t.name, t) |> dict

            let writeLine (line: string) : Task<unit> =
                task {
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
                    let! line = stdin.ReadLineAsync()

                    if isNull line then
                        go <- false // stdin closed → exit
                    elif String.IsNullOrWhiteSpace line then
                        ()
                    else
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
                        | Some(Some method, Some idEl, paramsEl) ->
                            // detached + self-contained error swallow: a write error while shutting down can't surface as unobserved
                            (task {
                                try
                                    do! handle idEl method paramsEl
                                with _ ->
                                    ()
                            })
                            |> ignore
                        | _ -> () // a notification, or a line with no method — nothing to answer
            with _ ->
                () // stdin broke / was closed mid-read → end the loop and let the process exit
        }
