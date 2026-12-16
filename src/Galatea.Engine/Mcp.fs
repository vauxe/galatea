namespace Galatea.Engine

open System
open System.Threading
open System.Threading.Tasks
open Galatea.Core

type McpToolInfo =
    {
        serverName: string
        toolName: string
        qualifiedName: string
        description: string
        inputSchema: string
        readOnly: bool
    }

type McpSearchError = { server: string; error: string }

type McpSearchResult =
    {
        tools: McpToolInfo list
        errors: McpSearchError list
    }

open System.Collections.Generic
open System.IO
open System.Net.Http
open System.Runtime.ExceptionServices
open System.Text
open System.Text.Json
open Galatea
open Galatea.Engine.JsonPrimitives
open ModelContextProtocol.Client
open ModelContextProtocol.Protocol

module private Mcp =
    let limit = 4 * 1024 * 1024
    let refuse reason = raise (InvalidDataException reason)

    // Enforce the bound before the SDK can buffer an unterminated line or a chunked response.
    type BoundedStream(source: Stream, perLine: bool, release: unit -> unit) =
        inherit Stream()
        let mutable used = 0

        let count (bytes: ReadOnlySpan<byte>) =
            for value in bytes do
                used <- if perLine && value = 10uy then 0 else used + 1

                if used > limit then
                    refuse "MCP message too large."

            bytes.Length

        override _.CanRead = true
        override _.CanSeek = false
        override _.CanWrite = false
        override _.Length = raise (NotSupportedException())

        override _.Position
            with get () = raise (NotSupportedException())
            and set _ = raise (NotSupportedException())

        override _.SetLength _ = raise (NotSupportedException())
        override _.Flush() = ()
        override _.Write(_, _, _) = raise (NotSupportedException())
        override _.Seek(_, _) = raise (NotSupportedException())

        override _.Read(buffer, offset, length) =
            count (ReadOnlySpan(buffer, offset, source.Read(buffer, offset, length)))

        override _.ReadAsync(buffer: Memory<byte>, ct) =
            ValueTask<int>(
                task {
                    let! n = source.ReadAsync(buffer, ct)
                    return count (Span<byte>.op_Implicit(buffer.Span.Slice(0, n)))
                }
            )

        override this.ReadAsync(buffer, offset, length, ct) =
            this.ReadAsync(buffer.AsMemory(offset, length), ct).AsTask()

        override this.Dispose(disposing) =
            if disposing then
                release ()

            base.Dispose disposing

    type Handler(endpoint: Uri, headers: (string * string) list, timeout) =
        inherit
            DelegatingHandler(
                new SocketsHttpHandler(
                    ConnectTimeout = timeout,
                    AllowAutoRedirect = false,
                    UseCookies = false,
                    UseProxy = false
                )
            )

        member private _.Send(request, ct) = base.SendAsync(request, ct)

        override this.SendAsync(request, ct) =
            task {
                if request.RequestUri <> endpoint then
                    refuse "Unexpected MCP endpoint."

                for name, value in headers do
                    request.Headers.Add(name, value)

                let! response = this.Send(request, ct)

                try
                    let body = response.Content

                    if body.Headers.ContentLength.GetValueOrDefault() > int64 limit then
                        refuse "MCP response too large."

                    let! stream = body.ReadAsStreamAsync ct
                    let content = new StreamContent(new BoundedStream(stream, false, body.Dispose))

                    for header in body.Headers do
                        content.Headers.TryAddWithoutValidation(header.Key, header.Value) |> ignore

                    response.Content <- content
                    return response
                with ex ->
                    response.Dispose()
                    ExceptionDispatchInfo.Throw ex
                    return raise ex
            }

    let http home name url bearer headers timeout =
        let uri = Uri(url, UriKind.Absolute)

        if
            (uri.Scheme <> "https" && (uri.Scheme <> "http" || not uri.IsLoopback))
            || uri.UserInfo <> ""
            || uri.Fragment <> ""
        then
            refuse "Expected HTTPS or loopback HTTP."

        let credential minChar source =
            let raw = ProviderCommon.readCredential home source

            let value =
                match source with
                | CredentialSource.KeyFile _ -> raw.TrimEnd('\r', '\n').Trim(' ')
                | CredentialSource.Environment _ -> raw.Trim(' ')

            if
                not (Config.validHeaderValue value)
                || String.exists (fun c -> c < minChar) value
            then
                refuse "Invalid MCP credential."

            value

        let values =
            [
                match bearer with
                | Some source -> "Authorization", "Bearer " + credential '!' source
                | None -> ()
                for key, source in headers do
                    match source with
                    | McpHeader.Secret secret -> key, credential ' ' secret
                    | McpHeader.Value value -> key, value
            ]

        let settings =
            HttpClientTransportOptions(
                Name = name,
                Endpoint = uri,
                TransportMode = HttpTransportMode.StreamableHttp,
                EnableStandaloneGetStream = false,
                ConnectionTimeout = timeout
            )

        let http = new HttpClient(new Handler(uri, values, timeout), Timeout = timeout)
        let transport = new HttpClientTransport(settings, http, ownsHttpClient = true)
        transport :> IClientTransport, (fun () -> transport.DisposeAsync().AsTask())

    let stdio command args allowlist ct =
        task {
            let env =
                (Config.currentLaunchEnv (), allowlist)
                ||> List.fold (fun env key ->
                    match Environment.GetEnvironmentVariable key with
                    | null -> env
                    | value -> Map.add key value env)

            let! launch = Process.spawnSeparate command args env limit ct
            let stdin, stdout, close = launch |> Result.defaultWith refuse
            let bounded = new BoundedStream(stdout, true, stdout.Dispose)
            return StreamClientTransport(stdin, bounded) :> IClientTransport, close
        }

    let discover (server: McpServerConfig) (client: McpClient) ct =
        task {
            let tools = ResizeArray<McpToolInfo>()
            let cursors, names = HashSet<string>(), HashSet<string>()
            let mutable cursor = null
            let mutable more = not (isNull client.ServerCapabilities.Tools)
            let mutable size = 0

            while more do
                let! page =
                    client.ListToolsAsync(ListToolsRequestParams(Cursor = cursor), cancellationToken = ct)

                for tool in page.Tools do
                    let name = server.ToolPrefix + tool.Name
                    let schema = tool.InputSchema.GetRawText()
                    let description = tool.Description |> Option.ofObj |> Option.defaultValue ""
                    let schemaSize = Encoding.UTF8.GetByteCount schema
                    size <- size + schemaSize + Encoding.UTF8.GetByteCount description

                    if
                        name.Length > 64
                        || not (Config.validMcpName tool.Name && names.Add name)
                        || tool.InputSchema.ValueKind <> JsonValueKind.Object
                        || schemaSize > 65536
                        || size > limit
                        || tools.Count >= 1024
                    then
                        refuse "Invalid or oversized MCP tool catalog."

                    tools.Add
                        {
                            serverName = server.name
                            toolName = tool.Name
                            qualifiedName = name
                            description = description
                            inputSchema = schema
                            readOnly = server.readOnly
                        }

                cursor <- page.NextCursor
                more <- not (isNull cursor)

                if more && (cursors.Count >= 64 || not (cursors.Add(nonNull cursor))) then
                    refuse "MCP pagination limit."

            return tools |> Seq.sortBy _.qualifiedName |> List.ofSeq
        }

    let arguments (root: JsonElement) =
        if root.ValueKind <> JsonValueKind.Object then
            Error "Expected a JSON object."
        elif Encoding.UTF8.GetByteCount(root.GetRawText()) > limit then
            Error "MCP arguments too large."
        else
            let args = Dictionary<string, JsonElement>()
            let mutable duplicate = false

            let rec check (value: JsonElement) =
                match value.ValueKind with
                | JsonValueKind.Object ->
                    let names = HashSet<string>(StringComparer.Ordinal)

                    for p in value.EnumerateObject() do
                        if not (names.Add p.Name) then
                            duplicate <- true
                        elif not duplicate then
                            check p.Value
                | JsonValueKind.Array ->
                    for item in value.EnumerateArray() do
                        if not duplicate then
                            check item
                | _ -> ()

            for p in root.EnumerateObject() do
                if not (args.TryAdd(p.Name, p.Value.Clone())) then
                    duplicate <- true
                elif not duplicate then
                    check p.Value

            if duplicate then
                Error "Duplicate MCP argument."
            else
                Ok args

    let output filesDir (response: CallToolResult) =
        let text, images = ResizeArray<string>(), ResizeArray<MediaRef>()

        for block in response.Content do
            match block with
            | :? TextContentBlock as part -> text.Add part.Text
            | :? ImageContentBlock as image ->
                match filesDir with
                | Some dir when images.Count < 8 -> images.Add(Workspace.saveImage dir (image.DecodedData.ToArray()))
                | _ -> text.Add "[MCP image omitted]"
            | other -> text.Add $"[MCP {other.Type}]"

        if response.StructuredContent.HasValue then
            text.Add(response.StructuredContent.Value.GetRawText())

        let bytes = Encoding.UTF8.GetBytes(String.concat "\n" text)

        let spill =
            match filesDir with
            | Some dir when bytes.Length > Spill.inlineLimit ->
                Config.ensurePrivateDir dir
                let id = $"mcp-{Guid.NewGuid():N}.txt"
                UnixFileStatus.atomicWrite (Path.Combine(dir, id)) false (fun file -> file.Write bytes)
                Some id
            | _ -> None

        let suffix = spill |> Option.map Spill.pointer |> Option.defaultValue ""

        let length =
            Process.utf8PrefixLength bytes (min bytes.Length (Spill.inlineLimit - suffix.Length))

        {
            content = Encoding.UTF8.GetString(bytes, 0, length) + suffix
            images = List.ofSeq images
            spillId = spill
            isError = response.IsError.GetValueOrDefault()
        }

    type Server(home, server: McpServerConfig, stopped: CancellationToken) =
        let timeout = TimeSpan.FromMilliseconds(int64 (defaultArg server.timeoutMs 15000))
        let gate = new SemaphoreSlim(1, 1)
        let mutable session: (McpClient * (unit -> Task)) option = None

        [<VolatileField>]
        let mutable tools: McpToolInfo list option = None

        // Count the owner until cancellation has closed admission. A gap
        // between two calls can never signal shutdown prematurely.
        let mutable pending = 1

        let drained =
            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        let releaseUser () =
            if Interlocked.Decrement(&pending) = 0 then
                drained.TrySetResult() |> ignore

        let connect ct =
            task {
                let! transport, release =
                    match server.transport with
                    | McpTransport.Stdio(command, args, env) -> stdio command args env ct
                    | McpTransport.Http(url, bearer, headers) ->
                        Task.FromResult(http home server.name url bearer headers timeout)

                let mutable started = None

                let close () =
                    task {
                        let disposeClient () =
                            match started with
                            | Some(client: McpClient) -> client.DisposeAsync().AsTask()
                            | None -> Task.CompletedTask

                        let first, last =
                            match server.transport with
                            | McpTransport.Stdio _ -> release, disposeClient
                            | McpTransport.Http _ -> disposeClient, release

                        use _cleanup =
                            { new IAsyncDisposable with
                                member _.DisposeAsync() = ValueTask(last ())
                            }

                        do! first ()
                    }

                try
                    let options =
                        McpClientOptions(ProtocolVersion = "2025-11-25", InitializationTimeout = timeout)

                    let! client = McpClient.CreateAsync(transport, options, cancellationToken = ct)
                    started <- Some client

                    if tools.IsNone then
                        let! snapshot = discover server client ct
                        tools <- Some snapshot

                    session <- Some(client, fun () -> close () :> Task)
                    return client
                with ex ->
                    do! close ()
                    ExceptionDispatchInfo.Throw ex
                    return raise ex
            }

        let acquire (token: CancellationToken) =
            task {
                do! gate.WaitAsync token

                try
                    token.ThrowIfCancellationRequested()

                    match session with
                    | Some(client, _) -> return client
                    | None -> return! connect token
                finally
                    gate.Release() |> ignore
            }

        // Client identity is the connection version. Another failed request
        // may already have retired this client and allowed a reconnect.
        let disconnect (expected: McpClient option) =
            task {
                do! gate.WaitAsync()

                try
                    match session with
                    | Some(client, close) when expected |> Option.forall (fun old -> obj.ReferenceEquals(client, old)) ->
                        session <- None
                        do! close ()
                    | Some _
                    | None -> ()
                finally
                    gate.Release() |> ignore
            }

        member _.Config = server

        member _.Run
            (
                ct: CancellationToken,
                action: McpClient -> McpToolInfo list -> CancellationToken -> Task<Result<'a, string>>
            ) =
            task {
                Interlocked.Increment(&pending) |> ignore

                try
                    if stopped.IsCancellationRequested then
                        return Error "MCP server unavailable."
                    else
                        use deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, stopped)
                        deadline.CancelAfter timeout
                        let token = deadline.Token

                        try
                            let! client = acquire token

                            try
                                return! action client tools.Value token
                            with
                            | :? OperationCanceledException when token.IsCancellationRequested ->
                                return Error "MCP request cancelled or timed out."
                            | :? ModelContextProtocol.McpProtocolException -> return Error "MCP protocol error."
                            | ex ->
                                do! disconnect (Some client)
                                ExceptionDispatchInfo.Throw ex
                                return raise ex
                        // boundary: MCP servers and SDK failures can include credentials or untrusted output.
                        with
                        | :? OperationCanceledException -> return Error "MCP request cancelled or timed out."
                        | _ -> return Error "MCP transport or protocol error."
                finally
                    releaseUser ()
            }

        member this.Catalog ct =
            match tools with
            | Some snapshot -> Task.FromResult(Ok snapshot)
            | None -> this.Run(ct, fun _ snapshot _ -> Task.FromResult(Ok snapshot))

        // The owner cancels admission and all waiters before closing.
        member _.Close() =
            task {
                releaseUser ()
                do! drained.Task

                use _gate = gate
                tools <- None
                do! disconnect None
            }

[<Sealed; NoEquality; NoComparison>]
type McpManager(config: AppConfig, ?filesDir: string, ?home: string) =
    let defaultDir = filesDir
    let stopped = new CancellationTokenSource()

    let servers =
        let root = lazy (Option.defaultWith Config.galateaHome home)

        if not (Config.validMcpServers config.mcpServers) then
            invalidArg "config" "Invalid MCP server configuration."

        config.mcpServers
        |> List.map (fun s -> Mcp.Server(root.Value, s, stopped.Token))

    let close =
        lazy
            (task {
                use _owner = stopped
                do! stopped.CancelAsync()
                let! _ = servers |> List.map _.Close() |> Task.WhenAll
                return ()
            }
            :> Task)

    member _.SearchTools
        (query: string, serverFilter: string option, maxResults: int, readOnlyOnly: bool, ct: CancellationToken)
        =
        task {
            ct.ThrowIfCancellationRequested()

            let targets =
                servers
                |> List.filter (fun s ->
                    (not readOnlyOnly || s.Config.readOnly)
                    && Option.forall ((=) s.Config.name) serverFilter)

            if maxResults < 1 || maxResults > 64 then
                return Error "max_results must be between 1 and 64."
            elif serverFilter.IsSome && targets.IsEmpty then
                return Error "Unknown or ineligible MCP server."
            else
                let! catalogs = targets |> List.map (fun s -> s.Catalog ct) |> Task.WhenAll
                ct.ThrowIfCancellationRequested()
                let hits = ResizeArray<McpToolInfo>()
                let errors = ResizeArray<McpSearchError>()
                let mutable failure = None

                let matches (s: string) =
                    s.Contains(query, StringComparison.OrdinalIgnoreCase)

                for server, catalog in Seq.zip targets catalogs do
                    match catalog with
                    | Error reason when server.Config.required || serverFilter.IsSome ->
                        failure <- Some $"MCP server '{server.Config.name}': {reason}"
                    | Error reason ->
                        errors.Add
                            {
                                server = server.Config.name
                                error = reason
                            }
                    | Ok tools ->
                        for tool in tools do
                            if
                                hits.Count < maxResults
                                && (matches tool.qualifiedName || matches tool.description)
                            then
                                hits.Add tool

                return
                    match failure with
                    | Some reason -> Error reason
                    | None ->
                        Ok
                            {
                                tools = List.ofSeq hits
                                errors = List.ofSeq errors
                            }
        }

    member _.CallTool(qualifiedName: string, arguments: JsonElement, ct: CancellationToken, ?filesDir: string) =
        match
            Config.mcpServerForTool config.mcpServers qualifiedName
            |> Option.bind (fun target -> servers |> List.tryFind (fun server -> server.Config.name = target.name)),
            Mcp.arguments arguments
        with
        | None, _ -> Task.FromResult(Error "Unknown MCP server.")
        | _, Error e -> Task.FromResult(Error e)
        | Some server, Ok args ->
            server.Run(
                ct,
                fun client tools token ->
                    task {
                        match List.tryFind (fun t -> t.qualifiedName = qualifiedName) tools with
                        | None -> return Error "Unknown MCP tool."
                        | Some tool ->
                            let request = CallToolRequestParams(Name = tool.toolName, Arguments = args)
                            let! result = client.CallToolAsync(request, cancellationToken = token)

                            return
                                Storage.protect (fun () -> Mcp.output (Option.orElse defaultDir filesDir) result)
                                |> Result.mapError (fun _ -> "Cannot save MCP output.")
                    }
            )

    member _.DisposeAsync() = ValueTask(close.Value)

    interface IAsyncDisposable with
        member this.DisposeAsync() = this.DisposeAsync()
