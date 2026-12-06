module internal AotProvider

open System
open System.Buffers
open System.Buffers.Binary
open System.Collections.Concurrent
open System.IO
open System.Net
open System.Runtime.ExceptionServices
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open AotProcess

module Json =
    type Write = Utf8JsonWriter -> unit
    let str (s: string) (w: Utf8JsonWriter) = w.WriteStringValue s
    let num (n: int) (w: Utf8JsonWriter) = w.WriteNumberValue n

    let obj (fields: (string * Write) list) (w: Utf8JsonWriter) =
        w.WriteStartObject()

        for k, v in fields do
            w.WritePropertyName k
            v w

        w.WriteEndObject()

    let arr (items: Write list) (w: Utf8JsonWriter) =
        w.WriteStartArray()

        for item in items do
            item w

        w.WriteEndArray()

    let render write =
        let bytes = ArrayBufferWriter<byte>()
        use w = new Utf8JsonWriter(bytes)
        write w
        w.Flush()
        Encoding.UTF8.GetString bytes.WrittenSpan

    let parse (text: string) =
        use doc = JsonDocument.Parse text
        doc.RootElement.Clone()

    let field (name: string) (e: JsonElement) = e.GetProperty name
    let text name e = (field name e).GetString() |> nonNull

    let hasText name value (e: JsonElement) =
        match e.TryGetProperty(name: string) with
        | true, v -> v.ValueKind = JsonValueKind.String && v.GetString() = value
        | _ -> false

open Json

let files =
    [ "four.png"; "four.jpg"; "four.webp"; "wide.gif"; "linear.png"; "rotated.jpg" ]

let sql =
    "SELECT 'fts-' || m.session_id AS found FROM messages_fts JOIN messages m ON m.seq=messages_fts.rowid WHERE messages_fts MATCH 'seam' AND m.session_id='golden'"

let routes =
    [
        "openai", "/v1/responses"
        "openai-compat", "/v1/chat/completions"
        "anthropic", "/v1/messages"
    ]

let private calls =
    [
        "mcp__local__echo", obj []
        "session_query", obj [ "sql", str sql ]
        for file in files do
            "read", obj [ "path", str file ]
    ]

let private reply = "AOT-stream-ok"

let private events route tools =
    let event t fields = obj (("type", str t) :: fields)
    let empty = obj []
    let toolCalls = if tools then calls else []
    let indexed = List.indexed toolCalls

    [
        match route with
        | "/v1/responses" ->
            let item i value =
                event "response.output_item.done" [ "output_index", num i; "item", value ]

            for i, (name, args) in indexed do
                item
                    i
                    (event
                        "function_call"
                        [
                            "id", str $"fc_{i}"
                            "call_id", str $"c{i}"
                            "name", str name
                            "arguments", str (render args)
                        ])

            if not tools then
                event "response.output_text.delta" [ "output_index", num 0; "content_index", num 0; "delta", str reply ]

                item
                    0
                    (event
                        "message"
                        [
                            "id", str "msg_0"
                            "role", str "assistant"
                            "content", arr [ event "output_text" [ "text", str reply ] ]
                        ])

            event "response.completed" [ "response", obj [ "status", str "completed" ] ]
        | "/v1/messages" ->
            event "message_start" [ "message", event "message" [ "usage", obj [ "input_tokens", num 12 ] ] ]

            let block i content delta =
                [
                    event "content_block_start" [ "index", num i; "content_block", content ]
                    event "content_block_delta" [ "index", num i; "delta", delta ]
                    event "content_block_stop" [ "index", num i ]
                ]

            for i, (name, args) in indexed do
                yield!
                    block
                        i
                        (event "tool_use" [ "id", str $"c{i}"; "name", str name; "input", empty ])
                        (event "input_json_delta" [ "partial_json", str (render args) ])

            if not tools then
                yield! block 0 (event "text" [ "text", str "" ]) (event "text_delta" [ "text", str reply ])

            event
                "message_delta"
                [
                    "delta", obj [ "stop_reason", str (if tools then "tool_use" else "end_turn") ]
                    "usage", obj [ "output_tokens", num 4 ]
                ]

            event "message_stop" []
        | "/v1/chat/completions" ->
            let choice fields =
                obj [ "choices", arr [ obj (("index", num 0) :: fields) ] ]

            let delta =
                if tools then
                    obj
                        [
                            "tool_calls",
                            arr
                                [
                                    for i, (name, args) in indexed do
                                        event
                                            "function"
                                            [
                                                "index", num i
                                                "id", str $"c{i}"
                                                "function", obj [ "name", str name; "arguments", str (render args) ]
                                            ]
                                ]
                        ]
                else
                    obj [ "content", str reply ]

            choice [ "delta", delta ]

            choice
                [
                    "delta", empty
                    "finish_reason", str (if tools then "tool_calls" else "stop")
                ]
        | _ -> invalidOp $"Unexpected provider route {route}"
    ]
    |> List.map render
    |> fun frames ->
        if route = "/v1/chat/completions" then
            frames @ [ "[DONE]" ]
        else
            frames

type Server(afterTools: unit -> Task<unit>) =
    let listener, endpoint = LoopbackHttp.listenHttp ()
    let cancel = new CancellationTokenSource()
    let requests = ConcurrentDictionary<string, int * JsonElement>()

    let serve (ctx: HttpListenerContext) =
        task {
            use response = ctx.Response

            let send (text: string) =
                task {
                    do! response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(text).AsMemory(), cancel.Token)
                    do! response.OutputStream.FlushAsync(cancel.Token)
                }

            match ctx.Request.HttpMethod with
            | "GET" ->
                response.ContentType <- "application/json"
                do! send """{"data":[{"id":"gpt-4o"}]}"""
            | "POST" ->
                require
                    (ctx.Request.ContentLength64 > 0L
                     && ctx.Request.ContentLength64 <= 32L * 1024L * 1024L)
                    "Invalid provider request length"

                use! doc =
                    JsonDocument.ParseAsync(ctx.Request.InputStream, cancellationToken = cancel.Token)

                let body = doc.RootElement
                require ((field "stream" body).ValueKind = JsonValueKind.True) "Expected a streaming request"
                let route = (ctx.Request.Url |> nonNull).AbsolutePath

                let n, _ =
                    requests.AddOrUpdate(route, (1, body.Clone()), fun _ (n, _) -> n + 1, body.Clone())

                match n with
                | 1 -> ()
                | 2 -> do! afterTools ()
                | _ -> invalidOp $"Unexpected POST #{n} for {route}"

                response.ContentType <- "text/event-stream"
                response.SendChunked <- true

                for frame in events route (n = 1) do
                    do! send ("data: " + frame + "\n\n")
            | method -> invalidOp $"Unexpected HTTP method {method}"
        }

    let serving =
        task {
            try
                while not cancel.IsCancellationRequested do
                    let! ctx = listener.GetContextAsync().WaitAsync(cancel.Token)
                    do! serve ctx
            with
            | :? OperationCanceledException
            | :? HttpListenerException
            | :? ObjectDisposedException
            | :? IOException when cancel.IsCancellationRequested -> ()
            | error ->
                // boundary: Stop the listener when the server can no longer process requests.
                listener.Close()
                ExceptionDispatchInfo.Throw error
        }

    let cleanup =
        lazy
            (task {
                try
                    cancel.Cancel()
                    listener.Close()
                    do! serving.WaitAsync(TimeSpan.FromSeconds 5.)
                finally
                    cancel.Dispose()
            })

    member _.Url = endpoint + "v1"
    member _.Requests route = requests[route]

    interface IAsyncDisposable with
        member _.DisposeAsync() = ValueTask(cleanup.Value)

    interface IDisposable with
        member _.Dispose() = cleanup.Value.GetAwaiter().GetResult()

let prepareImages golden work =
    for file in List.take 5 files do
        File.Copy(Path.Combine(golden, file), Path.Combine(work, file))

    let jpeg = File.ReadAllBytes(Path.Combine(work, "four.jpg"))

    let exif =
        Convert.FromHexString "FFE1002245786966000049492A0008000000010012010300010000000600000000000000"

    File.WriteAllBytes(Path.Combine(work, "rotated.jpg"), Array.concat [ jpeg[..1]; exif; jpeg[2..] ])

let private images body =
    let decode (s: string) =
        require (not (Seq.exists Char.IsWhiteSpace s)) "Whitespace in base64 image"
        Convert.FromBase64String s

    let rec visit (e: JsonElement) =
        seq {
            match e.ValueKind with
            | JsonValueKind.Array ->
                for child in e.EnumerateArray() do
                    yield! visit child
            | JsonValueKind.Object when hasText "type" "image" e && fst (e.TryGetProperty "source") ->
                yield decode (text "data" (field "source" e))
            | JsonValueKind.Object when hasText "type" "input_image" e || hasText "type" "image_url" e ->
                let image = field "image_url" e

                let url =
                    if image.ValueKind = JsonValueKind.String then
                        image.GetString() |> nonNull
                    else
                        text "url" image

                yield decode (url.Split(',', 2)[1])
            | JsonValueKind.Object ->
                for p in e.EnumerateObject() do
                    yield! visit p.Value
            | _ -> ()
        }

    visit body |> Seq.toList

let verify (server: Server) cli work =
    task {
        for kind, route in routes do
            let! (output: string) =
                cli
                    [
                        "-p"
                        "--permission-mode"
                        "bypass"
                        "--provider"
                        kind
                        "--model"
                        "gpt-4o"
                        "--output-format"
                        "stream-json"
                        "Exercise the release fixture"
                    ]

            use lines = new StringReader(output)

            let frames =
                Seq.initInfinite (fun _ -> lines.ReadLine())
                |> Seq.takeWhile (isNull >> not)
                |> Seq.map (nonNull >> parse)
                |> Seq.toArray

            let check condition message =
                require condition $"{kind} ({frames.Length} NDJSON frames): {message}"

            check (not (Array.isEmpty frames)) "empty streamed turn"
            check (Array.last frames |> hasText "event" "turn_finished") "expected turn_finished as the final event"

            let deltas =
                frames
                |> Array.filter (hasText "event" "session.delta")
                |> Array.map (field "data" >> text "text")
                |> String.concat ""

            check (deltas.Contains(reply, StringComparison.Ordinal)) "missing streamed reply"

            let n, body = server.Requests route
            let raw = body.GetRawText()

            check
                (n = 2
                 && raw.Contains("MCP_REPLY_7351", StringComparison.Ordinal)
                 && raw.Contains("fts-golden", StringComparison.Ordinal))
                "missing POST or tool results"

            let received = images body
            check (received.Length = files.Length) $"received {received.Length} images"

            let source file =
                File.ReadAllBytes(Path.Combine(work, file))

            for file in [ "four.png"; "four.jpg"; "four.webp"; "linear.png" ] do
                check (List.contains (source file) received) $"changed {file}"

            let resized (b: byte[]) =
                let uint32At offset =
                    BinaryPrimitives.ReadUInt32BigEndian(ReadOnlySpan<byte>(b, offset, 4))

                b.Length >= 24
                && uint32At 0 = 0x89504e47u
                && uint32At 16 = 2048u
                && uint32At 20 = 28u

            check (List.exists resized received) "missing resized GIF as PNG"
            let original = source "four.jpg"

            let rotated =
                received
                |> List.filter (fun b -> b[..1] = [| 0xffuy; 0xd8uy |] && b <> original)
                |> List.exactlyOne

            let frame =
                MemoryExtensions.IndexOf(ReadOnlySpan<byte>(rotated), ReadOnlySpan<byte>([| 0xffuy; 0xc0uy |]))

            check
                (frame >= 0
                 && BinaryPrimitives.ReadUInt16BigEndian(ReadOnlySpan<byte>(rotated, frame + 5, 2)) = 48us
                 && BinaryPrimitives.ReadUInt16BigEndian(ReadOnlySpan<byte>(rotated, frame + 7, 2)) = 32us)
                "invalid EXIF rotation"

            printfn "%s: %d HTTP POSTs, %d NDJSON frames, %d verified images" kind n frames.Length received.Length
    }
