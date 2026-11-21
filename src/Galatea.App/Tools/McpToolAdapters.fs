namespace Galatea.App.Tools

open System
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Agent
open Galatea.App.Common

/// Tools discovered on configured MCP servers, named `mcp__<server>__<tool>`.
module McpToolAdapters =
    [<Literal>]
    let private maximumMediaBytes = 20 * 1024 * 1024

    // Duplicate of the private connection owner in McpTools.fs; delete that copy with McpTools.fs.
    // One live client per mount. When its transport has closed, the next call connects again and repeats the
    // initialize handshake. The catalog discovered at startup stays frozen, as for an expired HTTP session.
    type private Connection(options: McpMountOptions, connect: unit -> McpClient, first: McpClient) =
        let own (client: McpClient) =
            let release = lazy (client.dispose ())

            { client with
                dispose = fun () -> release.Value }

        let gate = new SemaphoreSlim(1, 1)
        let mutable current = own first
        let mutable closed = 0

        let cleanup =
            lazy
                (let failures = ResizeArray<exn>()

                 let dispose client =
                     try
                         client.dispose ()
                     // boundary: Disposal collects every client failure and reports them together.
                     with failure ->
                         failures.Add failure

                 let before = Volatile.Read(&current)
                 // Interrupt a replacement handshake before waiting for its gate.
                 dispose before
                 gate.Wait()

                 try
                     if not (obj.ReferenceEquals(before, current)) then
                         dispose current
                 finally
                     gate.Release() |> ignore

                 if failures.Count > 0 then
                     raise (AggregateException(failures)))

        let requireOpen () =
            if Volatile.Read(&closed) <> 0 then
                raise (ObjectDisposedException "MCP mount")

        member _.Client(cancellation: CancellationToken) =
            task {
                cancellation.ThrowIfCancellationRequested()
                requireOpen ()

                if not ((Volatile.Read(&current)).isClosed ()) then
                    return Volatile.Read(&current)
                else
                    do! gate.WaitAsync cancellation

                    try
                        requireOpen ()

                        if current.isClosed () then
                            current.dispose ()
                            cancellation.ThrowIfCancellationRequested()
                            requireOpen ()
                            let next = connect () |> own
                            Volatile.Write(&current, next)
                            // Publishing before initialize gives Close ownership of the new client.
                            if Volatile.Read(&closed) <> 0 then
                                next.dispose ()
                                requireOpen ()

                            do! McpDiscovery.initialize options.discoveryTimeout next cancellation

                        requireOpen ()
                        return current
                    finally
                        gate.Release() |> ignore
            }

        member _.Close() =
            Interlocked.Exchange(&closed, 1) |> ignore
            cleanup.Value

    [<RequireQualifiedAccess>]
    type internal Item =
        | Text of string
        | Media of mediaType: string * bytes: byte array

    let private stringProperty (name: string) (item: JsonElement) =
        match item.TryGetProperty name with
        | true, value when value.ValueKind = JsonValueKind.String -> value.GetString() |> Option.ofObj
        | _ -> None

    let private decodeMedia label (mediaType: string) (encoded: string) =
        if int64 encoded.Length > int64 maximumMediaBytes / 3L * 4L + 8L then
            Error $"%s{label} exceeds the %d{maximumMediaBytes}-byte limit."
        else
            try
                Ok(Convert.FromBase64String encoded)
            with :? FormatException ->
                Error $"%s{label} contains invalid base64."
        |> Result.map (fun bytes -> Item.Media(mediaType, bytes))

    let private item (value: JsonElement) : Result<Item, string> =
        if value.ValueKind <> JsonValueKind.Object then
            Error "MCP content items must be objects."
        else
            match stringProperty "type" value with
            | Some "text" ->
                stringProperty "text" value
                |> Option.map (Item.Text >> Ok)
                |> Option.defaultValue (Error "MCP text content requires string field 'text'.")
            | Some("image" | "audio" as kind) ->
                match stringProperty "data" value, stringProperty "mimeType" value with
                | Some data, Some mediaType -> decodeMedia ("MCP " + kind) mediaType data
                | _ -> Error $"MCP %s{kind} content requires string fields 'data' and 'mimeType'."
            // Resources and later content kinds are shown to the model as their JSON.
            | Some _ -> Ok(Item.Text(value.GetRawText()))
            | None -> Error "MCP content items require string field 'type'."

    /// The error flag and content of a `tools/call` result.
    let internal resultItems (response: JsonElement) =
        if response.ValueKind <> JsonValueKind.Object then
            Error "The MCP tools/call result must be an object."
        else
            let failed =
                match response.TryGetProperty "isError" with
                | false, _ -> Ok false
                | true, value when value.ValueKind = JsonValueKind.True -> Ok true
                | true, value when value.ValueKind = JsonValueKind.False -> Ok false
                | true, _ -> Error "The MCP result field 'isError' must be a boolean."

            let content =
                match response.TryGetProperty "content" with
                | false, _ -> Ok []
                | true, value when value.ValueKind = JsonValueKind.Array ->
                    value.EnumerateArray()
                    |> Seq.fold
                        (fun items value ->
                            items
                            |> Result.bind (fun items -> item value |> Result.map (fun i -> i :: items)))
                        (Ok [])
                    |> Result.map List.rev
                | true, _ -> Error "The MCP result field 'content' must be an array."

            let structured =
                match response.TryGetProperty "structuredContent" with
                | false, _ -> Ok []
                | true, value when value.ValueKind = JsonValueKind.Object -> Ok [ Item.Text(value.GetRawText()) ]
                | true, _ -> Error "The MCP result field 'structuredContent' must be an object."

            match failed, content, structured with
            | Ok failed, Ok content, Ok structured -> Ok(failed, content @ structured)
            | Error reason, _, _
            | _, Error reason, _
            | _, _, Error reason -> Error reason

    let private extension (mediaType: string) =
        match mediaType with
        | "image/png" -> ".png"
        | "image/jpeg" -> ".jpg"
        | "image/gif" -> ".gif"
        | "image/webp" -> ".webp"
        | "audio/wav" -> ".wav"
        | "audio/mpeg" -> ".mp3"
        | "audio/ogg" -> ".ogg"
        | "audio/flac" -> ".flac"
        | _ -> ".bin"

    let private parts (context: ToolContext) (name: string) items =
        items
        |> List.map (function
            | Item.Text text -> Part.Text text
            | Item.Media(mediaType, bytes) ->
                let saved = context.save (name + extension mediaType) bytes

                if mediaType.StartsWith("image/", StringComparison.Ordinal) then
                    Part.Image(saved, mediaType)
                else
                    let (FileRef file) = saved
                    Part.Text $"The tool returned %s{mediaType} content, saved as %s{file}.")

    let private adapter (connection: Connection) (declaration: McpDiscovery.MountedDeclaration) : ToolAdapter =
        { spec =
            { name = declaration.publicName
              description = declaration.description
              schema = McpDiscovery.schemaText declaration }
          kind = ToolKind.External
          inlineWait = TimeSpan.FromSeconds 30.
          target = fun _ arguments -> ToolJson.parseAnyObject arguments |> Result.map (fun _ -> Target.Nothing)
          run =
            fun context arguments cancellation ->
                task {
                    cancellation.ThrowIfCancellationRequested()

                    match ToolJson.parseAnyObject arguments with
                    | Error reason -> return Outcome.Failed reason
                    | Ok arguments ->
                        try
                            let! client = connection.Client cancellation

                            let! response =
                                client.call
                                    "tools/call"
                                    {| name = declaration.serverName
                                       arguments = arguments |}
                                    cancellation

                            cancellation.ThrowIfCancellationRequested()

                            match resultItems response with
                            | Error reason -> return Outcome.Unknown reason
                            | Ok(true, items) ->
                                let text =
                                    items
                                    |> List.choose (function
                                        | Item.Text text -> Some text
                                        | Item.Media _ -> None)
                                    |> String.concat "\n"

                                return
                                    Outcome.Failed(
                                        if text = "" then
                                            "The MCP tool reported an error."
                                        else
                                            text
                                    )
                            | Ok(false, []) -> return Outcome.Returned [ Part.Text "(no content)" ]
                            | Ok(false, items) -> return Outcome.Returned(parts context declaration.serverName items)
                        with :? McpSessionExpiredException as failure ->
                            return Outcome.Failed failure.Message
                } }

    /// A mounted server: its tools and the owner of its connection.
    type Mount =
        { tools: ToolAdapter list
          close: unit -> unit }

    let internal mountClient (options: McpMountOptions) (connect: unit -> McpClient) (cancellation: CancellationToken) =
        task {
            cancellation.ThrowIfCancellationRequested()
            let first = connect ()
            // Discovery names tools `<prefix>_<tool>`, so this prefix yields `mcp__<server>__<tool>`.
            let prefix = "mcp__" + options.prefix + "_"
            let! declarations = McpDiscovery.discoverClient prefix options.discoveryTimeout first cancellation
            let connection = Connection(options, connect, first)

            return
                { tools = declarations |> List.map (adapter connection)
                  close = connection.Close }
        }

    // Duplicate of McpTools.credential, without Core text types; delete that copy with McpTools.fs.
    let private credential auth =
        match auth with
        | None -> Ok None
        | Some(McpAuth.Environment name) ->
            Environment.GetEnvironmentVariable name
            |> Option.ofObj
            |> Option.map Some
            |> ResultWorkflow.ofOption "MCP credential environment variable is missing."
        | Some(McpAuth.File path) ->
            let bytes = BoundedIO.readFile 16_384 "MCP credential file" path
            Ok(Some((UTF8Encoding(false, true).GetString bytes).Trim()))
        |> Result.bind McpHttpClient.validateCredential

    let private connect (options: McpMountOptions) () =
        match options.transport with
        | McpMountTransport.Stdio(maximum, command, arguments) ->
            McpStdioTransport.stdioTransport maximum command arguments
            |> McpJsonRpcClient.connect options.callTimeout
        | McpMountTransport.Http(maximum, url) ->
            McpHttpClient.connectHttp options.callTimeout maximum url (fun () ->
                credential options.auth |> Result.defaultWith (InvalidDataException >> raise))

    /// Connects to one server and discovers its tools. Startup failures are an `Error`.
    let mount (options: McpMountOptions) (cancellation: CancellationToken) : Task<Result<Mount, string>> =
        task {
            try
                cancellation.ThrowIfCancellationRequested()

                let authorization =
                    match options.transport with
                    | McpMountTransport.Stdio _ -> Ok None
                    | McpMountTransport.Http _ -> credential options.auth

                match authorization with
                | Error reason -> return Error reason
                | Ok _ ->
                    let! mounted = mountClient options (connect options) cancellation
                    return Ok mounted
            with
            | :? OperationCanceledException as failure when
                cancellation.IsCancellationRequested && failure.CancellationToken = cancellation
                ->
                return raise failure
            // boundary: MCP mount converts discovery, transport, or auth startup exceptions into configuration Error.
            | failure -> return Error failure.Message
        }
