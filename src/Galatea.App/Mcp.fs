namespace Galatea.App

open System
open System.IO
open System.Diagnostics
open System.Collections.Generic
open System.Collections.Concurrent
open System.Net.Http
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

// A Model Context Protocol (MCP) client: mounts an external MCP server's tools as registry entries behind the one
// `CallTool` verb, so the whole open universe of MCP tools — and other agents, including Claude Code itself — becomes
// data the model can reach, with ZERO core change. The server is external code the OWNER configures and trusts; its tool
// results are untrusted text/media, quarantined as a `Returned` ToolOutcome exactly like any other tool. Transport is
// either stdio (a spawned process) or owner-trusted MCP Streamable HTTP; concurrent calls are matched to responses by id.
module Mcp =

    // The MCP protocol revision this client advertises in `initialize` — the current stable (date = last
    // breaking protocol change). We use only the stable core (initialize / tools / resources / prompts), which is
    // unchanged across recent revisions, so a server that supports an older one stays compatible (it responds with its
    // own version; the core calls are version-agnostic). Sent as the `MCP-Protocol-Version` header on HTTP requests too.
    [<Literal>]
    let private protocolVersion = "2025-11-25"

    // A line-oriented duplex transport (one JSON-RPC message per line). Abstracted behind a record so the client
    // is testable against an in-memory server without spawning a process.
    type Transport =
        { send: string -> Task<unit> // write one message line
          receive: unit -> Task<string option> // read one message line; None = closed
          dispose: unit -> unit }

    // stdio transport over a spawned process: its stdin/stdout carry newline-delimited JSON-RPC. stderr is the
    // server's own diagnostics; we don't read it (drain it so the pipe can't fill and block the child).
    let stdioTransport (command: string) (args: string list) : Transport =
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
        proc.BeginErrorReadLine() // drain stderr (discarded) so a chatty server can't deadlock on a full pipe
        // A model call step's CallTools dispatch concurrently, so two calls can hit `send` at once; StandardInput is a non-thread-
        // safe StreamWriter, so serialize the writes (else concurrent WriteLineAsync throws or interleaves, breaking framing).
        let sendGate = new SemaphoreSlim(1, 1)

        { send =
            fun line ->
                task {
                    do! sendGate.WaitAsync()

                    try
                        do! proc.StandardInput.WriteLineAsync line
                        do! proc.StandardInput.FlushAsync()
                    finally
                        sendGate.Release() |> ignore
                }
          receive =
            fun () ->
                task {
                    let! line = proc.StandardOutput.ReadLineAsync()
                    return if isNull line then None else Some line
                }
          dispose =
            fun () ->
                try
                    if not proc.HasExited then
                        proc.Kill true
                with _ ->
                    ()

                try
                    proc.Dispose()
                with _ ->
                    () // Kill terminates the child; Dispose releases the Process handle + the redirected stream handles

                sendGate.Dispose() }

    // HTTP transport (MCP Streamable HTTP): POST each JSON-RPC message to `url`; the response is either a single
    // application/json message or a text/event-stream (SSE) carrying one or more messages — both are fed into an
    // internal queue that `receive` drains, so it fits the same line-oriented Transport with no change to `connect`.
    // The owner configures the URL and trusts it (like a spawned stdio command), and it is often localhost, so no
    // SSRF allowlist is applied here. A standalone server→client GET-SSE stream is not opened — request/response
    // covers initialize / tools / resources / prompts; add it when a server needs unsolicited pushes.
    let httpTransport (url: string) : Transport =
        // SocketsHttpHandler with a bounded PooledConnectionLifetime so a long-lived mount re-resolves DNS (a
        // process-lifetime HttpClient otherwise pins its connection to a stale IP across a gateway failover).
        let http =
            new HttpClient(new SocketsHttpHandler(PooledConnectionLifetime = TimeSpan.FromMinutes 2.0))

        let incoming = Channel.CreateUnbounded<string>()
        let cts = new CancellationTokenSource() // dispose cancels in-flight POST/reads, so a held-open SSE stream can't strand a connection
        let mutable sessionId: string option = None // MCP sessions: echo the server-assigned Mcp-Session-Id back
        // POST one message; feed each response message into `incoming` AS IT ARRIVES (the reader resolves the call by
        // id — `connect` does not await this, so a server that holds the SSE stream open never stalls the call).
        let pump (line: string) : Task<unit> =
            task {
                use req = new HttpRequestMessage(HttpMethod.Post, url)
                req.Content <- new StringContent(line, Encoding.UTF8, "application/json")

                req.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream")
                |> ignore

                req.Headers.TryAddWithoutValidation("MCP-Protocol-Version", protocolVersion)
                |> ignore // the spec requires this header on HTTP requests

                if sessionId.IsSome then
                    req.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId.Value) |> ignore

                let! resp = http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                let mutable sidVals: IEnumerable<string> = null

                if resp.Headers.TryGetValues("Mcp-Session-Id", &sidVals) then
                    sessionId <- Some(Seq.head sidVals)

                if not resp.IsSuccessStatusCode then
                    // a non-2xx is an honest transport failure → fail the call (connect fails its tcs), never a silent stall
                    let! body = resp.Content.ReadAsStringAsync cts.Token

                    return
                        raise (
                            Exception(
                                sprintf
                                    "mcp HTTP %d: %s"
                                    (int resp.StatusCode)
                                    (if body.Length > 200 then body.Substring(0, 200) else body)
                            )
                        )
                else
                    let ct =
                        match resp.Content.Headers.ContentType with
                        | null -> ""
                        | c -> c.MediaType

                    if ct = "text/event-stream" then
                        // SSE: a message is the `data:` lines of one event, joined by '\n' (one optional leading space
                        // stripped per the spec); a blank line ends the event → enqueue the JSON-RPC message it carried.
                        use! stream = resp.Content.ReadAsStreamAsync cts.Token
                        use reader = new StreamReader(stream)
                        let sb = StringBuilder()

                        let dispatch () =
                            if sb.Length > 0 then
                                incoming.Writer.TryWrite(sb.ToString().TrimEnd '\n') |> ignore
                                sb.Clear() |> ignore

                        let mutable go = true

                        while go do
                            let! ln = reader.ReadLineAsync cts.Token

                            if isNull ln then
                                go <- false
                            elif ln = "" then
                                dispatch ()
                            elif ln.StartsWith("data:", StringComparison.Ordinal) then
                                let v = ln.Substring 5

                                sb
                                    .Append(
                                        if v.StartsWith(" ", StringComparison.Ordinal) then
                                            v.Substring 1
                                        else
                                            v
                                    )
                                    .Append
                                    '\n'
                                |> ignore
                            else
                                () // ignore event: / id: / retry: / comments

                        dispatch () // a stream that ends without a final blank line still delivers its message
                    else
                        let! body = resp.Content.ReadAsStringAsync cts.Token

                        if not (String.IsNullOrWhiteSpace body) then
                            incoming.Writer.TryWrite body |> ignore
            }

        { send = fun line -> pump line
          receive =
            fun () ->
                task {
                    let! ok = incoming.Reader.WaitToReadAsync().AsTask()

                    if not ok then
                        return None
                    else
                        let! l = incoming.Reader.ReadAsync().AsTask()
                        return Some l
                }
          dispose =
            fun () ->
                try
                    cts.Cancel()
                with _ ->
                    ()

                incoming.Writer.TryComplete() |> ignore

                try
                    http.Dispose()
                with _ ->
                    () }

    // A connected client: one reader loop matches each response to its pending request by id, so calls are safely
    // concurrent over the single pipe. `call` awaits a result; `notify` fires a no-id notification.
    type Client =
        { call: string -> obj -> Task<JsonElement> // method, params → the `result` element (raises on error/close)
          notify: string -> obj -> Task<unit>
          dispose: unit -> unit }

    let private emptyObj: obj = Dictionary<string, obj>() // serializes to {}

    let connect (callTimeout: TimeSpan) (t: Transport) : Client =
        let pending = ConcurrentDictionary<int, TaskCompletionSource<JsonElement>>()
        let mutable nextId = 0
        let mutable closed = false // read/written via Volatile so a call sees the reader's close promptly

        let failAllPending () =
            for kv in pending do
                kv.Value.TrySetException(Exception "mcp transport closed") |> ignore

        // a single response is routed to its waiter; a notification (no id) or unknown id is ignored; a malformed
        // line is skipped (never crashes the reader).
        let dispatch (line: string) =
            try
                use doc = JsonDocument.Parse line
                let root = doc.RootElement

                match root.TryGetProperty "id" with
                | true, idEl when idEl.ValueKind = JsonValueKind.Number ->
                    match pending.TryRemove(idEl.GetInt32()) with
                    | true, tcs ->
                        match root.TryGetProperty "error" with
                        | true, err ->
                            // the server is byte-untrusted: bound the error text (the success path caps content/
                            // structuredContent; this error path must too) so a huge error payload can't flood the ledger.
                            let raw = err.GetRawText()

                            let raw =
                                if raw.Length > 2000 then
                                    raw.Substring(0, 2000) + "… (truncated)"
                                else
                                    raw

                            tcs.TrySetException(Exception("mcp error: " + raw)) |> ignore
                        | _ ->
                            match root.TryGetProperty "result" with
                            | true, res -> tcs.TrySetResult(res.Clone()) |> ignore // Clone: detach from the disposed doc
                            | _ ->
                                tcs.TrySetException(Exception "mcp response has neither result nor error")
                                |> ignore
                    | _ -> () // unknown id — ignore
                | _ -> () // a notification, or a server→client request: we advertise no client capabilities, so we never expect one — ignore
            with _ ->
                ()

        let reader =
            task {
                try
                    let mutable go = true

                    while go do
                        let! line = t.receive ()

                        match line with
                        | None -> go <- false
                        | Some l -> dispatch l
                with _ ->
                    ()

                Volatile.Write(&closed, true)
                failAllPending ()
            }

        reader |> ignore // hot background loop; tied to the transport's lifetime (dispose closes the transport →
        // `receive` returns None → this loop ends; no separate join needed)

        let call (method: string) (params': obj) : Task<JsonElement> =
            task {
                let id = Interlocked.Increment(&nextId)

                let tcs =
                    TaskCompletionSource<JsonElement> TaskCreationOptions.RunContinuationsAsynchronously

                pending.[id] <- tcs
                // A deadline that EVICTS the pending entry if no response arrives — transport hygiene, not model-call
                // ceiling. Without it an unresponsive server would orphan one tcs per call for the process's life.
                // Disposed when the call resolves, so a normal response cancels the timer.
                use cts = new CancellationTokenSource()

                use _evict =
                    cts.Token.Register(fun () ->
                        match pending.TryRemove id with
                        | true, t ->
                            t.TrySetException(
                                TimeoutException(
                                    sprintf "mcp call '%s' timed out after %gs" method callTimeout.TotalSeconds
                                )
                            )
                            |> ignore
                        | _ -> ())
                // re-check AFTER inserting: if the reader closed the transport in the window between our check and
                // the insert, fail this call now (failAllPending may have already passed our id) rather than awaiting
                // a response that will never come.
                if Volatile.Read(&closed) then
                    pending.TryRemove id |> ignore
                    tcs.TrySetException(Exception "mcp transport closed") |> ignore
                else
                    // Fire the send WITHOUT awaiting its completion: an HTTP transport's send streams the whole
                    // response, which for a server that holds its POST-SSE stream open never returns — but the reader
                    // resolves us by id as soon as the response arrives, so we must await the tcs, not the send. A
                    // send error (POST error / closed pipe) fails this pending call honestly instead of stalling it.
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
                            pending.TryRemove id |> ignore

                            tcs.TrySetException(
                                if isNull st.Exception then
                                    Exception "mcp send failed"
                                else
                                    st.Exception :> exn
                            )
                            |> ignore),
                        TaskContinuationOptions.OnlyOnFaulted
                    )
                    |> ignore

                    cts.CancelAfter callTimeout // arm the eviction deadline (cancelled on dispose when the call resolves)

                return! tcs.Task
            }

        let notify (method: string) (params': obj) : Task<unit> =
            t.send (
                JsonSerializer.Serialize
                    {| jsonrpc = "2.0"
                       method = method
                       ``params`` = params' |}
            )

        { call = call
          notify = notify
          dispose = t.dispose }

    // ---- mapping an MCP tools/call result to an honest, multimodal ToolOutcome ----

    // MCP tools/call requires an arguments object. Preserve valid input exactly and reject anything else; changing bad
    // input into `{}` would fabricate a different request.
    let private parseArguments (ToolArgs argsJson) : Result<JsonElement, string> =
        try
            use document = JsonDocument.Parse argsJson

            if document.RootElement.ValueKind = JsonValueKind.Object then
                let names = document.RootElement.EnumerateObject() |> Seq.map _.Name |> Seq.toList

                if names.Length = (names |> Set.ofList |> Set.count) then
                    Ok(document.RootElement.Clone())
                else
                    Error "MCP tool arguments must not contain duplicate fields"
            else
                Error "MCP tool arguments must be a JSON object"
        with
        | :? JsonException
        | :? ArgumentNullException -> Error "MCP tool arguments must be a valid JSON object"

    // The server is owner-trusted to run, but its bytes are untrusted. Text stays complete and flows through the one
    // Oversized boundary that preserves it in a blob. Binary media has a hard ingest bound; crossing it is Uncertain,
    // never a truncated or fabricated Returned result.
    [<Literal>]
    let private maxImageBytes = 8388608 // 8 MiB per decoded image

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
                            try
                                let s = d.GetString()

                                if s.Length > maxImageBytes / 3 * 4 + 8 then
                                    issues.Add "an image exceeded the 8 MiB ingest bound"
                                else
                                    let bytes = Convert.FromBase64String s

                                    if bytes.Length <= maxImageBytes then
                                        let! ref = blobs.put (mt.GetString()) bytes
                                        parts.Add(Image ref)
                                    else
                                        issues.Add "an image exceeded the 8 MiB ingest bound"
                            with _ ->
                                issues.Add "an image item contained invalid base64"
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
            let! outcome = handler request

            // A completed JSON-RPC response closes this adapter invocation. Work that the remote endpoint accepted
            // into its own lifecycle is external state, not a second unobserved dispatch from this invocation.
            return
                { outcome = outcome
                  quiescence = ProvenStopped }
        }

    let private reconcileRpc (_: EffectAttempt) =
        Task.FromResult(StillUnknown "the MCP endpoint supplied no call-linked reconciliation evidence")

    let private preflightRpc parse handler args : Result<PreparedEffectInvocation, ToolRefusal> =
        match parse args with
        | Error detail ->
            Error
                { code = "invalid_arguments"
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
        let raw = if isNull raw then "" else raw.Trim()

        try
            use document = JsonDocument.Parse raw

            if document.RootElement.ValueKind = JsonValueKind.Object then
                let names = document.RootElement.EnumerateObject() |> Seq.map _.Name |> Seq.toList

                if names.Length = (names |> Set.ofList |> Set.count) then
                    parse document.RootElement
                else
                    Error(label + " arguments must not contain duplicate fields")
            else
                Error(label + " arguments must be a JSON object")
        with
        | :? JsonException
        | :? ArgumentNullException -> Error(label + " arguments must be a valid JSON object")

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
                            Ok(GetPrompt(name, Some(arguments.Clone())))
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

    let private nextCursor (res: JsonElement) =
        match res.TryGetProperty "nextCursor" with
        | true, c when c.ValueKind = JsonValueKind.String && c.GetString() <> "" -> Some(c.GetString())
        | _ -> None

    [<Literal>]
    let private maxListPages = 256

    [<Literal>]
    let private maxListItems = 4096

    let private cursorForError (cursor: string) =
        if cursor.Length > 80 then
            cursor.Substring(0, 80) + "..."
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
                        if Set.contains cur seenCursors then
                            failwithf "mcp %s pagination repeated cursor '%s'" methodName (cursorForError cur)

                        seenCursors <- Set.add cur seenCursors
                        box {| cursor = cur |}

                pages <- pages + 1

                let! res = c.call methodName params'

                match res.TryGetProperty arrName with
                | true, arr when arr.ValueKind = JsonValueKind.Array ->
                    for x in arr.EnumerateArray() do
                        if items.Count >= maxListItems then
                            failwithf "mcp %s pagination exceeded %d items" methodName maxListItems

                        items.Add(x.Clone())
                | _ -> ()

                match nextCursor res with
                | Some cur when Set.contains cur seenCursors ->
                    failwithf "mcp %s pagination repeated cursor '%s'" methodName (cursorForError cur)
                | Some cur -> cursor <- Some cur
                | None -> go <- false

            return List.ofSeq items
        }

    // resources/read → complete text or a bounded native image. Unsupported/malformed/oversized binary is Uncertain.
    let private contentsToOutcome (blobs: BlobStore) (res: JsonElement) : Task<ToolOutcome> =
        task {
            let items =
                match res.TryGetProperty "contents" with
                | true, arr when arr.ValueKind = JsonValueKind.Array -> [ for x in arr.EnumerateArray() -> x ]
                | _ -> []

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
                        try
                            let s = b.GetString()

                            if s.Length > maxImageBytes / 3 * 4 + 8 then
                                issues.Add "a binary resource exceeded the 8 MiB ingest bound"
                            else
                                let bytes = Convert.FromBase64String s

                                if
                                    (mt.GetString()).StartsWith("image/", StringComparison.Ordinal)
                                    && bytes.Length <= maxImageBytes
                                then
                                    let! ref = blobs.put (mt.GetString()) bytes
                                    parts.Add(Image ref)
                                elif bytes.Length > maxImageBytes then
                                    issues.Add "a binary resource exceeded the 8 MiB ingest bound"
                                else
                                    issues.Add("unsupported binary resource media type: " + mt.GetString())
                        with _ ->
                            issues.Add "a binary resource contained invalid base64"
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
        let msgs =
            match res.TryGetProperty "messages" with
            | true, arr when arr.ValueKind = JsonValueKind.Array -> [ for m in arr.EnumerateArray() -> m ]
            | _ -> []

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

    // `<prefix>.resource`: no arg → resources/list; {uri} → resources/read.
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

    // `<prefix>.prompt`: no arg → prompts/list; {name [, arguments]} → prompts/get.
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
    // namespaced as "<prefix>.<tool>" (so two servers' tools never collide), each proxying tools/call. The whole
    // handshake is bounded by `timeout` (so a broken server can't hang startup); on timeout OR any failure the
    // transport is disposed (which kills the process, ends the reader, and errors the abandoned handshake — which
    // we observe so it isn't an unobserved exception), and None is returned. The Client is returned (and kept
    // alive) ONLY on success — so there is no leaked process or orphaned Client.
    let mount
        (blobs: BlobStore)
        (prefix: string)
        (timeout: TimeSpan)
        (callTimeout: TimeSpan)
        (t: Transport)
        : Task<(Entry list * Client) option> =
        task {
            let c = connect callTimeout t

            let handshake: Task<Entry list> =
                task {
                    let! initRes =
                        c.call
                            "initialize"
                            {| protocolVersion = protocolVersion
                               capabilities = emptyObj
                               clientInfo = {| name = "galatea"; version = "1" |} |}

                    do! c.notify "notifications/initialized" emptyObj
                    // which optional capabilities the server advertises (resources / prompts)
                    let hasCap (name: string) =
                        match initRes.TryGetProperty "capabilities" with
                        | true, caps when caps.ValueKind = JsonValueKind.Object ->
                            match caps.TryGetProperty name with
                            | true, _ -> true
                            | _ -> false
                        | _ -> false

                    let! toolEls = listAll c "tools/list" "tools"

                    let toolEntries =
                        toolEls
                        |> List.choose (fun el ->
                            match el.TryGetProperty "name" with
                            | true, n when n.ValueKind = JsonValueKind.String && n.GetString() <> "" ->
                                let toolName = n.GetString()

                                let desc =
                                    match el.TryGetProperty "description" with
                                    | true, d when d.ValueKind = JsonValueKind.String -> d.GetString()
                                    | _ -> toolName
                                // Pass the server-advertised parameter schema through to the model (the point of MCP's typed
                                // tools). Dropping it would force the model to guess the args from the description alone.
                                let schema =
                                    match el.TryGetProperty "inputSchema" with
                                    | true, s when s.ValueKind = JsonValueKind.Object -> Some(s.GetRawText())
                                    | _ -> None

                                let fullName = prefix + "." + toolName

                                Some(
                                    fullName,
                                    effectfulRpc
                                        (sprintf "mcp/%s/%s/tool/%s:v1" protocolVersion prefix toolName)
                                        { tool = ToolName fullName
                                          description = desc
                                          schema = schema }
                                        (preflightRpc parseArguments (callHandler blobs c toolName))
                                )
                            | _ -> None)
                    // resources / prompts: one dual-mode tool each, added only if the server advertised the MCP capability
                    let resourceEntries =
                        if hasCap "resources" then
                            [ (prefix + ".resource",
                               effectfulRpc
                                   (sprintf "mcp/%s/%s/resources:v1" protocolVersion prefix)
                                   { tool = ToolName(prefix + ".resource")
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
                            [ (prefix + ".prompt",
                               effectfulRpc
                                   (sprintf "mcp/%s/%s/prompts:v1" protocolVersion prefix)
                                   { tool = ToolName(prefix + ".prompt")
                                     description =
                                       "This server's prompts. Use {} to list them (name — description), or provide a name and optional arguments object to get one."
                                     schema =
                                       Some
                                           """{"oneOf":[{"type":"object","properties":{},"additionalProperties":false},{"type":"object","properties":{"name":{"type":"string","pattern":"\\S"},"arguments":{"type":"object"}},"required":["name"],"additionalProperties":false}]}""" }
                                   (preflightRpc parsePromptRequest (promptHandler c))) ]
                        else
                            []

                    return toolEntries @ resourceEntries @ promptEntries
                }

            try
                let! entries = handshake.WaitAsync timeout
                return Some(entries, c)
            with _ ->
                c.dispose () // kill the process → the reader ends and the abandoned handshake errors on transport close

                handshake.ContinueWith(fun (h: Task<Entry list>) -> h.Exception |> ignore)
                |> ignore // observe the error

                return None
        }
