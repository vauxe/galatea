namespace Galatea.App

open System
open System.Diagnostics
open System.Collections.Generic
open System.Collections.Concurrent
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Core

// A Model Context Protocol (MCP) client: mounts an external MCP server's tools as registry entries behind the one
// `Invoke` verb, so the whole open universe of MCP tools — and other agents, including Claude Code itself — becomes
// data she can reach, with ZERO core change. The server is external code the OWNER configures and trusts; its tool
// results are untrusted text/media, quarantined as a `Returned` Outcome exactly like any other tool. Transport is
// stdio (a spawned process, one JSON-RPC 2.0 message per line); concurrent calls are matched to responses by id.
module Mcp =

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
        for a in args do psi.ArgumentList.Add a
        let proc = new Process(StartInfo = psi)
        proc.Start() |> ignore
        proc.BeginErrorReadLine() // drain stderr (discarded) so a chatty server can't deadlock on a full pipe
        { send =
            fun line ->
                task {
                    do! proc.StandardInput.WriteLineAsync line
                    do! proc.StandardInput.FlushAsync()
                }
          receive =
            fun () ->
                task {
                    let! line = proc.StandardOutput.ReadLineAsync()
                    return (if isNull line then None else Some line)
                }
          dispose = fun () -> (try (if not proc.HasExited then proc.Kill true) with _ -> ()) }

    // A connected client: one reader loop matches each response to its pending request by id, so calls are safely
    // concurrent over the single pipe. `call` awaits a result; `notify` fires a no-id notification.
    type Client =
        { call: string -> obj -> Task<JsonElement> // method, params → the `result` element (raises on error/close)
          notify: string -> obj -> Task<unit>
          dispose: unit -> unit }

    let private emptyObj: obj = Dictionary<string, obj>() // serializes to {}

    let connect (t: Transport) : Client =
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
                        | true, err -> tcs.TrySetException(Exception("mcp error: " + err.GetRawText())) |> ignore
                        | _ ->
                            match root.TryGetProperty "result" with
                            | true, res -> tcs.TrySetResult(res.Clone()) |> ignore // Clone: detach from the disposed doc
                            | _ -> tcs.TrySetException(Exception "mcp response has neither result nor error") |> ignore
                    | _ -> () // unknown id — ignore
                | _ -> () // a notification, or a server→client request: we advertise no client capabilities, so we never expect one — ignore
            with _ -> ()

        let reader =
            task {
                try
                    let mutable go = true
                    while go do
                        let! line = t.receive ()
                        match line with
                        | None -> go <- false
                        | Some l -> dispatch l
                with _ -> ()
                Volatile.Write(&closed, true)
                failAllPending ()
            }
        reader |> ignore // hot background loop; tied to the transport's lifetime (dispose closes the transport →
        // `receive` returns None → this loop ends; no separate join needed)

        let call (method: string) (params': obj) : Task<JsonElement> =
            task {
                let id = Interlocked.Increment(&nextId)
                let tcs = TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously)
                pending.[id] <- tcs
                // re-check AFTER inserting: if the reader closed the transport in the window between our check and
                // the insert, fail this call now (failAllPending may have already passed our id) rather than awaiting
                // a response that will never come.
                if Volatile.Read(&closed) then
                    pending.TryRemove id |> ignore
                    tcs.TrySetException(Exception "mcp transport closed") |> ignore
                else
                    try
                        do! t.send (JsonSerializer.Serialize {| jsonrpc = "2.0"; id = id; method = method; ``params`` = params' |})
                    with ex ->
                        pending.TryRemove id |> ignore
                        tcs.TrySetException ex |> ignore
                return! tcs.Task
            }

        let notify (method: string) (params': obj) : Task<unit> =
            t.send (JsonSerializer.Serialize {| jsonrpc = "2.0"; method = method; ``params`` = params' |})

        { call = call; notify = notify; dispose = t.dispose }

    // ---- mapping an MCP tools/call result to an honest, multimodal Outcome ----

    // The model's opaque Args string → the MCP `arguments` object. A JSON object passes through; anything else
    // (a bare string, empty) becomes {} (the server validates against its own inputSchema and errors honestly).
    let private parseArguments (argsJson: string) : JsonElement =
        let fallback () = JsonDocument.Parse("{}").RootElement.Clone()
        let a = if isNull argsJson then "" else argsJson.Trim()
        if a.StartsWith "{" then
            try
                JsonDocument.Parse(a).RootElement.Clone()
            with _ ->
                fallback ()
        else
            fallback ()

    // The server is owner-trusted to run, but its bytes are untrusted: bound what one result can ingest so a buggy
    // or compromised server can't OOM her or fill her disk. (Assemble trims what reaches the PROMPT, but not what
    // lands in State/ledger/blobs — so the cap belongs here, at ingest.)
    [<Literal>]
    let private maxText = 262144 // 256 KiB of text per result
    [<Literal>]
    let private maxImageBytes = 8388608 // 8 MiB per decoded image

    // result.content is an array of blocks: {type:"text",text} | {type:"image",data(base64),mimeType} | … . Text
    // becomes a Text part; an image becomes a native Image part via the Blobs port (the reason Outcome is Part
    // list). Unknown block types are dropped. An MCP `isError:true` is the tool's OWN failure → still an opaque
    // Returned (she sees it, attributed/untrusted), never a fabricated success and never a boundary Refused.
    let private resultToOutcome (blobs: Blobs) (res: JsonElement) : Task<Outcome> =
        task {
            let blocks =
                match res.TryGetProperty "content" with
                | true, arr when arr.ValueKind = JsonValueKind.Array -> [ for b in arr.EnumerateArray() -> b ]
                | _ -> []
            let parts = ResizeArray<Part>()
            let mutable textLen = 0
            for block in blocks do
                match block.TryGetProperty "type" with
                | true, ty when ty.ValueKind = JsonValueKind.String ->
                    match ty.GetString() with
                    | "text" ->
                        match block.TryGetProperty "text" with
                        | true, txt when txt.ValueKind = JsonValueKind.String && textLen < maxText ->
                            let s = txt.GetString()
                            let s = if textLen + s.Length > maxText then s.Substring(0, maxText - textLen) else s
                            parts.Add(Text s)
                            textLen <- textLen + s.Length
                        | _ -> ()
                    | "image" ->
                        match block.TryGetProperty "data", block.TryGetProperty "mimeType" with
                        | (true, d), (true, mt) when d.ValueKind = JsonValueKind.String && mt.ValueKind = JsonValueKind.String ->
                            try
                                let bytes = Convert.FromBase64String(d.GetString())
                                if bytes.Length <= maxImageBytes then
                                    let! ref = blobs.put (mt.GetString()) bytes
                                    parts.Add(Image ref)
                            with _ -> () // undecodable image → drop it, never fabricate
                        | _ -> ()
                    | _ -> () // unknown block type — drop
                | _ -> ()
            let parts = if parts.Count = 0 then [ Text "(no content)" ] else List.ofSeq parts
            return Returned parts
        }

    // ---- mounting ----

    // A registry entry: a namespaced tool name + its (schema, handler).
    type Entry = string * (ToolSchema * ToolRegistry.Handler)

    // A tool-call handler bound to a connected client + the server-side tool name.
    let private callHandler (blobs: Blobs) (c: Client) (toolName: string) : ToolRegistry.Handler =
        fun (Args a) ->
            task {
                let! res = c.call "tools/call" {| name = toolName; arguments = parseArguments a |}
                return! resultToOutcome blobs res
            }

    // Initialize the connection, list the server's tools, and return one registry entry per tool — its name
    // namespaced as "<prefix>.<tool>" (so two servers' tools never collide), each proxying tools/call. The whole
    // handshake is bounded by `timeout` (so a broken server can't hang her wake); on timeout OR any failure the
    // transport is disposed (which kills the process, ends the reader, and faults the abandoned handshake — which
    // we observe so it isn't an unobserved exception), and None is returned. The Client is returned (and kept
    // alive) ONLY on success — so there is no leaked process or orphaned Client.
    let mount (blobs: Blobs) (prefix: string) (timeout: TimeSpan) (t: Transport) : Task<(Entry list * Client) option> =
        task {
            let c = connect t
            let handshake: Task<Entry list> =
                task {
                    let! _init =
                        c.call
                            "initialize"
                            {| protocolVersion = "2025-06-18"
                               capabilities = emptyObj
                               clientInfo = {| name = "galatea"; version = "1" |} |}
                    do! c.notify "notifications/initialized" emptyObj
                    let! toolsRes = c.call "tools/list" emptyObj
                    let toolEls =
                        match toolsRes.TryGetProperty "tools" with
                        | true, arr when arr.ValueKind = JsonValueKind.Array -> [ for el in arr.EnumerateArray() -> el ]
                        | _ -> []
                    return
                        toolEls
                        |> List.choose (fun el ->
                            match el.TryGetProperty "name" with
                            | true, n when n.ValueKind = JsonValueKind.String && n.GetString() <> "" ->
                                let toolName = n.GetString()
                                let desc =
                                    match el.TryGetProperty "description" with
                                    | true, d when d.ValueKind = JsonValueKind.String -> d.GetString()
                                    | _ -> toolName
                                let fullName = prefix + "." + toolName
                                Some(fullName, ({ tool = ToolRef fullName; description = desc }, callHandler blobs c toolName))
                            | _ -> None)
                }
            try
                let! entries = handshake.WaitAsync timeout
                return Some(entries, c)
            with _ ->
                c.dispose () // kill the process → the reader ends and the abandoned handshake faults on transport close
                handshake.ContinueWith(fun (h: Task<Entry list>) -> h.Exception |> ignore) |> ignore // observe the fault
                return None
        }
