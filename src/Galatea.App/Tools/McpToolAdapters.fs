namespace Galatea.App.Tools

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Agent
open Galatea.App.Common

/// Tools discovered on configured MCP servers, named `mcp__<server>__<tool>`.
module McpToolAdapters =
    [<Literal>]
    let private maximumMediaBytes = 20 * 1024 * 1024

    type private ConnectionState =
        | Disconnected
        | Connecting of McpClient
        | Ready of McpClient

    type private Connection(options: McpMountOptions, connect: unit -> McpClient, first: McpClient) =
        let own (client: McpClient) =
            let release = lazy (client.dispose ())

            { client with
                dispose = fun () -> release.Value }

        let gate = new SemaphoreSlim(1, 1)
        let stateGate = obj ()
        let mutable current = Ready(own first)
        let activity = McpLifetime("MCP mount", gate.Dispose)

        let replace state =
            let previous = current
            current <- state
            previous

        let dispose =
            function
            | Ready client
            | Connecting client -> client.dispose ()
            | Disconnected -> ()

        let cleanup =
            lazy (activity.Close(fun () -> lock stateGate (fun () -> replace Disconnected) |> dispose))

        let publish state =
            lock stateGate (fun () ->
                if activity.IsClosed then
                    false
                else
                    current <- state
                    true)

        let ready () =
            lock stateGate (fun () ->
                ObjectDisposedException.ThrowIf(activity.IsClosed, "MCP mount")

                match current with
                | Ready client when not (client.isClosed ()) -> Some client
                | _ -> None)

        member _.Client(cancellation: CancellationToken) =
            task {
                cancellation.ThrowIfCancellationRequested()
                use _active = activity.Enter()

                match ready () with
                | Some client -> return client
                | None ->
                    do! gate.WaitAsync cancellation

                    try
                        match ready () with
                        | Some client -> return client
                        | None ->
                            lock stateGate (fun () -> replace Disconnected) |> dispose
                            cancellation.ThrowIfCancellationRequested()
                            let next = connect () |> own

                            if not (publish (Connecting next)) then
                                next.dispose ()
                                raise (ObjectDisposedException "MCP mount")

                            try
                                do! McpDiscovery.initialize options.discoveryTimeout next cancellation

                                if not (publish (Ready next)) then
                                    raise (ObjectDisposedException "MCP mount")

                                return next
                            finally
                                lock stateGate (fun () ->
                                    match current with
                                    | Connecting _ -> current <- Disconnected
                                    | _ -> ())
                    finally
                        gate.Release() |> ignore
            }

        member _.Close() = cleanup.Value

    [<RequireQualifiedAccess>]
    type internal Item =
        | Text of string
        | Image of byte array
        | Audio of mediaType: string * bytes: byte array

    let private stringProperty (name: string) (item: JsonElement) =
        match item.TryGetProperty name with
        | true, value -> StrictJson.text value
        | _ -> None

    let private decodeMedia label (encoded: string) =
        if int64 encoded.Length > int64 maximumMediaBytes / 3L * 4L + 8L then
            Error $"%s{label} exceeds the %d{maximumMediaBytes}-byte limit."
        else
            try
                let bytes = Convert.FromBase64String encoded

                if bytes.Length > maximumMediaBytes then
                    Error $"%s{label} exceeds the %d{maximumMediaBytes}-byte limit."
                else
                    Ok bytes
            with :? FormatException ->
                Error $"%s{label} contains invalid base64."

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
                | Some data, Some mediaType ->
                    decodeMedia ("MCP " + kind) data
                    |> Result.map (fun bytes ->
                        if kind = "image" then
                            Item.Image bytes
                        else
                            Item.Audio(mediaType, bytes))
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

    let private parts prepareImage (context: ToolContext) (name: string) items =
        items
        |> ResultWorkflow.traverse (function
            | Item.Text text -> Ok(fun () -> Part.Text text)
            | Item.Image bytes ->
                prepareImage bytes
                |> Result.map (fun (mediaType, prepared) ->
                    fun () -> Part.Image(context.save (name + extension mediaType) prepared, mediaType))
            | Item.Audio(mediaType, bytes) ->
                Ok(fun () ->
                    let (FileRef file) = context.save (name + extension mediaType) bytes
                    Part.Text $"The tool returned %s{mediaType} content, saved as %s{file}."))
        |> Result.map (List.map (fun save -> save ()))

    let private adapter
        prepareImage
        source
        (connection: Connection)
        (declaration: McpDiscovery.MountedDeclaration)
        : ToolAdapter =
        { spec =
            { name = declaration.publicName
              description = declaration.description
              schema = McpDiscovery.schemaText declaration }
          source = source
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
                                        | Item.Image _
                                        | Item.Audio _ -> None)
                                    |> String.concat "\n"

                                return
                                    Outcome.Failed(
                                        if text = "" then
                                            "The MCP tool reported an error."
                                        else
                                            text
                                    )
                            | Ok(false, []) -> return Outcome.Returned [ Part.Text "(no content)" ]
                            | Ok(false, items) ->
                                match parts prepareImage context declaration.serverName items with
                                | Ok parts -> return Outcome.Returned parts
                                | Error reason -> return Outcome.Unknown reason
                        with :? McpSessionExpiredException as failure ->
                            return Outcome.Failed failure.Message
                } }

    /// A mounted server: its tools and the owner of its connection.
    type Mount =
        { tools: ToolAdapter list
          close: unit -> unit }

    let internal mountClient
        prepareImage
        (options: McpMountOptions)
        (connect: unit -> McpClient)
        (cancellation: CancellationToken)
        =
        task {
            cancellation.ThrowIfCancellationRequested()
            let first = connect ()
            let prefix = "mcp__" + options.prefix
            let! declarations = McpDiscovery.discoverClient prefix options.discoveryTimeout first cancellation
            let connection = Connection(options, connect, first)

            return
                { tools =
                    declarations
                    |> List.map (adapter prepareImage ("MCP: " + options.prefix) connection)
                  close = connection.Close }
        }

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
            Ok(Some((Utf8.decode bytes).Trim()))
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
    let mount prepareImage (options: McpMountOptions) (cancellation: CancellationToken) : Task<Result<Mount, string>> =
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
                    let! mounted = mountClient prepareImage options (connect options) cancellation
                    return Ok mounted
            with
            | :? OperationCanceledException as failure when
                cancellation.IsCancellationRequested && failure.CancellationToken = cancellation
                ->
                return raise failure
            // boundary: MCP mount converts discovery, transport, or auth startup exceptions into configuration Error.
            | failure -> return Error failure.Message
        }
