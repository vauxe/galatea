namespace Galatea.App.Tools

open Galatea.Core
open System
open System.Buffers.Text
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Runtime.ExceptionServices
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Agent
open Galatea.App.Common
open Galatea.App.Media
open Galatea.App.Providers
open Galatea.Protocol
open ModelContextProtocol
open ModelContextProtocol.Client
open ModelContextProtocol.Protocol

[<RequireQualifiedAccess>]
type McpMountTransport =
    | Stdio of maximumMessageBytes: int * command: string * arguments: string list * environment: Set<string>
    | Http of maximumResponseBytes: int * url: string * auth: CredentialSource option * headers: McpHeaderDto list

type McpMountOptions =
    {
        prefix: string
        required: bool
        readOnly: bool
        discoveryTimeout: TimeSpan
        callTimeout: TimeSpan
        transport: McpMountTransport
    }

module McpToolAdapters =
    let private maximumMediaBytes = 20 * 1024 * 1024

    exception private HttpConfigurationFailure of string

    let internal credential auth =
        BoundedIO.tryFile (fun () ->
            let token =
                match auth with
                | None -> None
                | Some(CredentialSource.Environment name) -> Environment.GetEnvironmentVariable name |> Option.ofObj
                | Some(CredentialSource.File path) ->
                    BoundedIO.readFile 16_386 "MCP credential file" path
                    |> Utf8.decode
                    |> _.Trim()
                    |> Some

            match auth, token with
            | None, _ -> Ok None
            | Some _, None -> Error "MCP credential environment variable is missing."
            | _, Some value when
                value.Length > 0
                && value.Length <= 16_384
                && Seq.forall (fun c -> c >= '!' && c <= '~') value
                ->
                Ok token
            | _ -> Error "MCP credential must contain 1 to 16,384 visible ASCII characters.")
        |> Result.mapError (fun _ -> "Cannot read the MCP credential file.")
        |> Result.bind id

    let private headerValue (header: McpHeaderDto) =
        let value =
            match header.value with
            | McpHeaderValueDto.Value value -> value
            | McpHeaderValueDto.Environment name ->
                match Environment.GetEnvironmentVariable name with
                | NonNull value -> value
                | Null -> raise (HttpConfigurationFailure "An MCP header environment variable is missing.")
            | McpHeaderValueDto.File path ->
                match ApiKeyStore.readOwnerOnlyUtf8File "MCP header file" path with
                | Ok value -> value
                | Error _ -> raise (HttpConfigurationFailure "Cannot read the MCP header file as owner-only UTF-8.")

        match McpHttpSettings.validateHeaderValue "MCP header value" value with
        | Ok() -> value
        | Error reason -> raise (HttpConfigurationFailure reason)

    let private limitError maximum =
        InvalidDataException $"MCP response exceeds the %d{maximum}-byte limit."

    type private BoundedStream(stream: Stream, maximum: int, perLine: bool, release: unit -> unit) =
        inherit Stream()

        let mutable used = 0

        let reject () =
            release ()
            raise (limitError maximum)

        let count (bytes: ReadOnlySpan<byte>) =
            if perLine then
                for value in bytes do
                    if value = 10uy || value = 13uy then
                        used <- 0
                    else
                        used <- used + 1

                        if used > maximum then
                            reject ()
            else
                if bytes.Length > maximum - used then
                    reject ()

                used <- used + bytes.Length

            bytes.Length

        override _.CanRead = true
        override _.CanSeek = false
        override _.CanWrite = false
        override _.Length = raise (NotSupportedException())

        override _.Position
            with get () = raise (NotSupportedException())
            and set _ = raise (NotSupportedException())

        override _.Flush() = raise (NotSupportedException())
        override _.Seek(_, _) = raise (NotSupportedException())
        override _.SetLength(_) = raise (NotSupportedException())
        override _.Write(_, _, _) = raise (NotSupportedException())

        override _.Read(buffer, offset, length) =
            count (ReadOnlySpan(buffer, offset, stream.Read(buffer, offset, length)))

        override _.ReadAsync(buffer: Memory<byte>, cancellation) =
            let pending = stream.ReadAsync(buffer, cancellation)

            if pending.IsCompletedSuccessfully then
                try
                    ValueTask<int>(count (Span<byte>.op_Implicit(buffer.Span.Slice(0, pending.Result))))
                with :? InvalidDataException as failure ->
                    ValueTask.FromException<int> failure
            else
                ValueTask<int>(
                    task {
                        let! read = pending
                        return count (Span<byte>.op_Implicit(buffer.Span.Slice(0, read)))
                    }
                )

        override this.ReadAsync(buffer, offset, length, cancellation) =
            this.ReadAsync(buffer.AsMemory(offset, length), cancellation).AsTask()

        override this.Dispose(disposing) =
            if disposing then
                release ()

            base.Dispose disposing

    type internal ResponseHandler
        (
            maximum: int,
            endpoint: Uri,
            auth: CredentialSource option,
            headers: McpHeaderDto list,
            inner: HttpMessageHandler
        ) =
        inherit DelegatingHandler(inner)

        let checkLength maximum (body: HttpContent) =
            let length = body.Headers.ContentLength

            if length.HasValue && length.Value > int64 maximum then
                raise (limitError maximum)

        let replaceContent (response: HttpResponseMessage) (replacement: HttpContent) =
            for header in response.Content.Headers do
                replacement.Headers.TryAddWithoutValidation(header.Key, header.Value) |> ignore

            response.Content <- replacement

        member private _.Send(request, cancellation) = base.SendAsync(request, cancellation)

        override this.SendAsync(request, cancellation) =
            task {
                match request.RequestUri with
                | null -> raise (InvalidDataException "MCP HTTP transport requested a different origin.")
                | destination when
                    endpoint.GetLeftPart(UriPartial.Authority)
                    <> destination.GetLeftPart(UriPartial.Authority)
                    ->
                    raise (InvalidDataException "MCP HTTP transport requested a different origin.")
                | _ -> ()

                match credential auth with
                | Error reason -> raise (InvalidDataException reason)
                | Ok(Some token) -> request.Headers.Authorization <- AuthenticationHeaderValue("Bearer", token)
                | Ok None -> ()

                for header in headers do
                    if not (request.Headers.TryAddWithoutValidation(header.name, headerValue header)) then
                        raise (HttpConfigurationFailure "An MCP header cannot be used on this HTTP request.")

                let! response = this.Send(request, cancellation)

                try
                    let body = response.Content

                    checkLength maximum body

                    let! stream = body.ReadAsStreamAsync cancellation
                    replaceContent response (new StreamContent(new BoundedStream(stream, maximum, false, body.Dispose)))
                    return response
                // boundary: failed resource body preparation releases the response.
                with failure ->
                    response.Dispose()
                    ExceptionDispatchInfo.Throw failure
                    return raise failure
            }

    let private asyncResource (release: unit -> Task) =
        { new IAsyncDisposable with
            member _.DisposeAsync() = ValueTask(release ())
        }

    [<NoComparison>]
    type private TransportOwner =
        | Stdio of ICommandProcess
        | Http of HttpClient

    type private Connection(client: McpClient, release: unit -> Task, owner: TransportOwner) =
        let mutable retired = false
        member _.Client = client
        member _.IsClosed = Volatile.Read(&retired) || client.Completion.IsCompleted
        member _.Retire() = Volatile.Write(&retired, true)

        member _.Close(cancellation: CancellationToken) : Task =
            task {
                match owner with
                | Stdio child ->
                    use _transport = asyncResource release
                    use _client = client
                    // EOF can make the server exit and orphan descendants before tree termination.
                    child.Stop()
                | Http http ->
                    use cleanup = CancellationTokenSource.CreateLinkedTokenSource cancellation
                    // The SDK sends DELETE without a cancellation token. Disposing this session's HTTP client aborts it.
                    cleanup.CancelAfter(TimeSpan.FromSeconds 1.)
                    use _abort = cleanup.Token.Register(fun () -> http.Dispose())
                    use _transport = asyncResource release
                    do! client.DisposeAsync()
            }

    let private httpTransport options maximum endpoint auth (headers: McpHeaderDto list) =
        let inner = HttpPool.CreateHandler()

        if not headers.IsEmpty then
            let names =
                HashSet<string>(headers |> Seq.map (fun header -> header.name), StringComparer.OrdinalIgnoreCase)

            inner.RequestHeaderEncodingSelector <- fun name _ -> if names.Contains name then Encoding.UTF8 else null

        let handler = new ResponseHandler(maximum, endpoint, auth, headers, inner)
        let http = new HttpClient(handler, Timeout = Timeout.InfiniteTimeSpan)

        let settings =
            HttpClientTransportOptions(
                Name = options.prefix,
                Endpoint = endpoint,
                ConnectionTimeout = options.discoveryTimeout
            )

        let transport = new HttpClientTransport(settings, http, ownsHttpClient = true)
        transport, (fun () -> transport.DisposeAsync().AsTask()), Http http

    let private initialize options transport release owner cancellation =
        task {
            try
                let clientOptions =
                    McpClientOptions(InitializationTimeout = options.discoveryTimeout)

                match options.transport with
                | McpMountTransport.Stdio _ -> clientOptions.ProtocolVersion <- "2025-11-25"
                | McpMountTransport.Http _ -> ()

                let! client =
                    McpClient.CreateAsync(transport, clientOptions, cancellationToken = cancellation)

                return Connection(client, release, owner)
            // boundary: failed SDK initialization releases the transport before propagating.
            with failure ->
                do! release ()
                ExceptionDispatchInfo.Throw failure
                return raise failure
        }

    let private connect environment (options: McpMountOptions) (cancellation: CancellationToken) =
        task {
            cancellation.ThrowIfCancellationRequested()

            match options.transport with
            | McpMountTransport.Stdio(maximum, command, args, passed) ->
                let child, input =
                    CommandProcess.StartWithInput(
                        command,
                        args,
                        Environment.CurrentDirectory,
                        keepEnvironment = environment passed
                    )

                let output =
                    new BoundedStream(child.StandardOutput, maximum, true, child.StandardOutput.Dispose)

                let stderr = child.StandardError.CopyToAsync Stream.Null
                let exited = child.WaitForExitAsync CancellationToken.None

                let release () =
                    task {
                        use _child = child
                        use _output = output

                        try
                            child.Stop()
                            input.Dispose()
                            let! _ = exited.WaitAsync ResourceCleanup.timeout
                            do! stderr.WaitAsync ResourceCleanup.timeout
                        finally
                            Galatea.Sync.observeFault stderr
                    }
                    :> Task

                return! initialize options (StreamClientTransport(input, output)) release (Stdio child) cancellation
            | McpMountTransport.Http(maximum, url, auth, headers) ->
                let transport, release, owner = httpTransport options maximum (Uri url) auth headers
                return! initialize options transport release owner cancellation
        }

    type private MountConnection(environment, options: McpMountOptions, first: Connection) =
        let stopped = new CancellationTokenSource()
        let calls = AsyncResourceGate(stopped.Token)
        let connections = AsyncResourceGate(stopped.Token)
        let mutable current = Some first

        let disconnect cancellation =
            let previous = current
            current <- None

            match previous with
            | Some connection -> connection.Close(cancellation)
            | None -> Task.CompletedTask

        let close =
            lazy
                (task {
                    use _stopped = stopped
                    let cancelled = stopped.CancelAsync()

                    try
                        do! Task.WhenAll(cancelled, calls.Close(), connections.Close())
                    with failure ->
                        try
                            do! disconnect CancellationToken.None
                        // boundary: Keep the drain failure when the mount also fails to disconnect.
                        with cleanup ->
                            failure.Data["MCP disconnect"] <- cleanup

                        ExceptionDispatchInfo.Throw failure

                    do! disconnect CancellationToken.None
                }
                :> Task)

        member private _.Get(cancellation: CancellationToken) =
            connections.Run(
                cancellation,
                fun stopped ->
                    task {
                        match current with
                        | Some connection when not connection.IsClosed -> return connection
                        | _ ->
                            do! disconnect stopped
                            use deadline = CancellationTokenSource.CreateLinkedTokenSource stopped
                            deadline.CancelAfter options.discoveryTimeout
                            let! next = connect environment options deadline.Token
                            current <- Some next
                            return next
                    }
            )

        member this.Call(cancellation, action: Connection -> CancellationToken -> Task<'T>) =
            calls.Use(
                cancellation,
                fun token ->
                    task {
                        let! connection = this.Get token
                        return! action connection token
                    }
            )

        member _.Close() = close.Value

    let rec internal isConnectionFailure (failure: exn) =
        match failure with
        | :? ClientTransportClosedException
        | :? System.Net.Sockets.SocketException
        | :? IOException -> true
        | :? HttpRequestException as http when
            http.StatusCode = Nullable HttpStatusCode.NotFound
            || not http.StatusCode.HasValue
            ->
            true
        | _ ->
            (match failure with
             | :? AggregateException as aggregate -> aggregate.InnerExceptions |> Seq.exists isConnectionFailure
             | _ -> false)
            || (failure.InnerException |> Option.ofObj |> Option.exists isConnectionFailure)

    let private failureReason maximum (failure: exn) =
        match failure.GetBaseException() with
        | HttpConfigurationFailure reason -> reason
        | :? McpException as error when
            error.Message.StartsWith("Server protocol version mismatch.", StringComparison.Ordinal)
            ->
            "The MCP server did not negotiate a supported protocol version."
        | :? InvalidDataException as invalid when
            invalid.Message = (limitError maximum).Message
            || invalid.Message.StartsWith("MCP credential", StringComparison.Ordinal)
            || invalid.Message = "Cannot read the MCP credential file."
            || invalid.Message = "MCP HTTP transport requested a different origin."
            || invalid.Message.StartsWith("MCP discovery ", StringComparison.Ordinal)
            ->
            invalid.Message
        | :? HttpIOException as http -> $"MCP HTTP transport failed ({http.HttpRequestError})."
        | :? OperationCanceledException
        | :? TimeoutException -> "MCP request timed out or the connection closed."
        | :? Sockets.SocketException as socket -> $"MCP socket failed ({socket.SocketErrorCode})."
        | :? System.ComponentModel.Win32Exception -> "The MCP server process could not be started or stopped."
        | :? McpProtocolException -> "The MCP server rejected the protocol request."
        | _ ->
            let rec transportReason (error: exn | null) =
                match error with
                | null -> "The MCP connection closed or returned an invalid response."
                | :? HttpRequestException as http when http.StatusCode.HasValue ->
                    $"MCP HTTP request failed with status %d{int http.StatusCode.Value}."
                | :? HttpRequestException as http -> $"MCP HTTP transport failed ({http.HttpRequestError})."
                | other -> transportReason other.InnerException

            transportReason failure

    let private responseLimit =
        function
        | McpMountTransport.Stdio(maximum, _, _, _)
        | McpMountTransport.Http(maximum, _, _, _) -> maximum

    let private describe (content: ContentBlock) =
        match content with
        | :? TextContentBlock as text -> text.Text
        | :? ImageContentBlock as image -> $"[MCP image: %s{image.MimeType}]"
        | :? AudioContentBlock as audio -> $"[MCP audio: %s{audio.MimeType}]"
        | :? EmbeddedResourceBlock as resource -> $"[MCP embedded resource: %s{resource.Resource.Uri}]"
        | :? ResourceLinkBlock as link -> $"[MCP resource link: %s{link.Uri}]"
        | _ -> $"[MCP content: %s{content.Type}]"

    let internal outcome prepareImage (context: ToolContext) name (response: CallToolResult) =
        let structured =
            response.StructuredContent
            |> Option.ofNullable
            |> Option.map _.GetRawText()
            |> Option.toList

        if response.IsError.GetValueOrDefault() then
            let text =
                Seq.append (Seq.map describe response.Content) structured |> String.concat "\n"

            Outcome.Failed(
                if text = "" then
                    "The MCP tool reported an error."
                else
                    text
            )
        else
            let parts =
                [
                    for content in response.Content do
                        match content with
                        | :? ImageContentBlock as image ->
                            let data = image.Data

                            if data.Length > (maximumMediaBytes + 2) / 3 * 4 then
                                Part.Text "MCP image exceeds the 20 MiB limit."
                            else
                                let mutable length = 0

                                match Base64.IsValid(data.Span, &length) with
                                | true when length > maximumMediaBytes ->
                                    Part.Text "MCP image exceeds the 20 MiB limit."
                                | true ->
                                    match prepareImage (image.DecodedData.ToArray()) with
                                    | Ok(mediaType, bytes) ->
                                        let extension = ImagePreparation.extension ".bin" mediaType

                                        Part.Image(context.save (name + extension) bytes, mediaType)
                                    | Error reason -> Part.Text("MCP image could not be prepared. " + reason)
                                | false -> Part.Text "MCP image contains invalid base64."
                        | other -> Part.Text(describe other)
                    yield! List.map Part.Text structured
                ]

            Outcome.Returned(
                if parts.IsEmpty then
                    [ Part.Text "(no content)" ]
                else
                    parts
            )

    let private adapter
        prepareImage
        (options: McpMountOptions)
        (connection: MountConnection)
        name
        (spec: ToolSpec)
        : ToolAdapter =
        {
            spec = spec
            source = ToolSource.External(options.prefix, "MCP (" + options.prefix + ")")
            effect =
                if options.readOnly then
                    ToolEffect.ReadOnly
                else
                    ToolEffect.HostOrExternal
            requiresWorkspace = not options.readOnly
            inlineWait = fun _ -> ToolInlineWait.milliseconds 30000u
            target = fun _ _ -> Ok Target.Nothing
            run =
                fun context arguments cancellation ->
                    task {
                        match ToolJson.parseAnyObject arguments with
                        | Error reason -> return Outcome.Failed reason
                        | Ok arguments ->
                            let parameters = Dictionary<string, JsonElement>(StringComparer.Ordinal)

                            for property in arguments.EnumerateObject() do
                                parameters.Add(property.Name, property.Value)

                            use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
                            deadline.CancelAfter options.callTimeout

                            let mutable active = None

                            let! result =
                                task {
                                    try
                                        return!
                                            connection.Call(
                                                deadline.Token,
                                                fun connected token ->
                                                    task {
                                                        active <- Some connected
                                                        token.ThrowIfCancellationRequested()

                                                        match context.CommitIfActive ignore with
                                                        | Error reason -> return Error reason
                                                        | Ok() ->
                                                            let! response =
                                                                connected.Client.CallToolAsync(
                                                                    CallToolRequestParams(
                                                                        Name = name,
                                                                        Arguments = parameters
                                                                    ),
                                                                    cancellationToken = token
                                                                )

                                                            return Ok response
                                                    }
                                            )
                                    // boundary: MCP invocation maps external SDK and transport failures to a tool outcome.
                                    with failure ->
                                        cancellation.ThrowIfCancellationRequested()

                                        if isConnectionFailure failure then
                                            active |> Option.iter _.Retire()

                                        return Error(failureReason (responseLimit options.transport) failure)
                                }

                            cancellation.ThrowIfCancellationRequested()

                            return
                                match result with
                                | Ok response -> outcome prepareImage context name response
                                | Error reason -> Outcome.Failed reason
                    }
                    |> ToolResult.fromTask
        }

    let private discover (client: McpClient) cancellation =
        task {
            let tools = ResizeArray<Tool>()
            let cursors = HashSet<string>(StringComparer.Ordinal)
            let mutable cursor = null
            let mutable more = not (isNull client.ServerCapabilities.Tools)

            while more do
                if cursors.Count >= 256 then
                    raise (InvalidDataException "MCP discovery exceeded 256 pages.")

                let! page =
                    client.ListToolsAsync(ListToolsRequestParams(Cursor = cursor), cancellationToken = cancellation)

                if page.Tools.Count > 4096 - tools.Count then
                    raise (InvalidDataException "MCP discovery exceeded 4,096 tools.")

                tools.AddRange page.Tools
                cursor <- page.NextCursor
                more <- not (isNull cursor)

                if more && not (cursors.Add(nonNull cursor)) then
                    raise (InvalidDataException "MCP discovery repeated a page cursor.")

            return tools
        }

    let private specs prefix (tools: seq<Tool>) =
        let names = HashSet<string>(StringComparer.Ordinal)

        tools
        |> Seq.toList
        |> ResultWorkflow.traverse (fun tool ->
            let name = $"mcp__%s{prefix}__%s{tool.Name}"

            if
                String.IsNullOrWhiteSpace tool.Name
                || name.Length > 64
                || not (Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '-' || c = '_') name)
            then
                Error
                    "MCP tool name must produce a model-facing name of 1 to 64 ASCII letters, digits, hyphens, or underscores."
            elif not (names.Add name) then
                Error $"MCP mount discovered duplicate tool '%s{name}'."
            elif tool.InputSchema.ValueKind <> JsonValueKind.Object then
                Error $"MCP tool '%s{name}' input schema must be a JSON object."
            else
                let schema = tool.InputSchema.GetRawText()

                if Utf8.byteCount schema > 65_536 then
                    Error $"MCP tool '%s{name}' input schema exceeds the schema size limit."
                else
                    StrictJson.withParsedObject "MCP input schema" schema _.Clone()
                    |> Result.map (fun parsed ->
                        tool.Name,
                        {
                            name = name
                            description = tool.Description |> Option.ofObj |> Option.defaultValue tool.Name
                            schema = JsonCodec.encodeToString JsonCodec.rawJson parsed
                        }))

    [<NoEquality; NoComparison>]
    type Mount =
        {
            tools: ToolAdapter list
            close: unit -> Task
        }

        interface IAsyncDisposable with
            member this.DisposeAsync() = ValueTask(this.close ())

    let mount
        environment
        prepareImage
        (options: McpMountOptions)
        (cancellation: CancellationToken)
        : Task<Result<Mount, string>> =
        task {
            use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
            deadline.CancelAfter options.discoveryTimeout

            try
                let! first = connect environment options deadline.Token

                let! discovered =
                    task {
                        try
                            let! tools = discover first.Client deadline.Token
                            return specs options.prefix tools
                        // boundary: failed discovery closes the initialized client before propagating.
                        with failure ->
                            do! first.Close(CancellationToken.None)
                            ExceptionDispatchInfo.Throw failure
                            return raise failure
                    }

                match discovered with
                | Error reason ->
                    do! first.Close(CancellationToken.None)
                    return Error reason
                | Ok declarations ->
                    let connection = MountConnection(environment, options, first)

                    return
                        Ok
                            {
                                tools =
                                    declarations
                                    |> List.map (fun (name, spec) -> adapter prepareImage options connection name spec)
                                close = connection.Close
                            }
            // boundary: MCP initialization and discovery turn external failures into mount errors.
            with failure ->
                cancellation.ThrowIfCancellationRequested()
                return Error(failureReason (responseLimit options.transport) failure)
        }
