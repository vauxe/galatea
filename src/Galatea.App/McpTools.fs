namespace Galatea.App

open System
open System.Globalization
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Json
open Galatea.Runtime

type MountedTools =
    { registrations: ToolAdapter list
      close: unit -> unit }

    interface IDisposable with
        member this.Dispose() = this.close ()

module McpTools =

    type private ResultPart =
        | Text of string
        | Media of mediaType: string * bytes: byte[]

    let private diagnostic (limits: ContentLimits) value =
        let text =
            if int64 (Utf8.byteCount value) <= limits.maxInlineUtf8Bytes then
                value
            else
                "MCP result could not be retained"

        match ExactText.tryCreate limits.maxInlineUtf8Bytes text with
        | Error failure -> invalidOp ("invalid MCP diagnostic text: " + failure.Message)
        | Ok exact ->
            AgentContent.tryCreate limits [ ContentPart.Text exact ]
            |> Result.defaultWith (fun failure -> invalidOp ("invalid MCP diagnostic: " + failure.Message))
            |> Problem.create

    let private decodeMedia maximumBytes label acceptsMediaType (mediaType: string) (encoded: string) =
        if not (acceptsMediaType mediaType) then
            Error(sprintf "%s has unsupported media type: %s" label mediaType)
        elif int64 encoded.Length > maximumBytes / 3L * 4L + 8L then
            Error(sprintf "%s exceeded the configured content bound" label)
        else
            try
                let bytes = Convert.FromBase64String encoded

                if bytes.LongLength <= maximumBytes then
                    Ok bytes
                else
                    Error(sprintf "%s exceeded the configured content bound" label)
            with :? FormatException ->
                Error(sprintf "%s contained invalid base64" label)

    let private decodeImage maximumBytes label mediaType encoded =
        decodeMedia
            maximumBytes
            label
            (fun media -> List.contains media [ "image/png"; "image/jpeg"; "image/gif"; "image/webp" ])
            mediaType
            encoded

    let private decodeAudio maximumBytes label mediaType encoded =
        decodeMedia
            maximumBytes
            label
            (fun media -> List.contains media [ "audio/wav"; "audio/mpeg"; "audio/ogg"; "audio/flac" ])
            mediaType
            encoded

    let private resultParts maximumMediaBytes (response: JsonElement) =
        if response.ValueKind <> JsonValueKind.Object then
            Error "MCP tools/call result must be an object"
        else
            let isError =
                match response.TryGetProperty "isError" with
                | false, _ -> Ok false
                | true, value when value.ValueKind = JsonValueKind.True -> Ok true
                | true, value when value.ValueKind = JsonValueKind.False -> Ok false
                | true, _ -> Error "MCP tools/call result field 'isError' must be a boolean"

            let content =
                match response.TryGetProperty "content" with
                | false, _ -> Ok []
                | true, value when value.ValueKind = JsonValueKind.Array -> Ok(value.EnumerateArray() |> Seq.toList)
                | true, _ -> Error "MCP tools/call result field 'content' must be an array"

            match isError, content with
            | Error failure, _
            | _, Error failure -> Error failure
            | Ok failed, Ok items ->
                let stringProperty (name: string) (item: JsonElement) =
                    match item.TryGetProperty name with
                    | true, value -> StrictJson.text value
                    | false, _ -> None

                let rec convert converted (remaining: JsonElement list) =
                    match remaining with
                    | [] ->
                        let structured =
                            match response.TryGetProperty "structuredContent" with
                            | false, _ -> Ok []
                            | true, value when value.ValueKind = JsonValueKind.Object -> Ok [ Text(value.GetRawText()) ]
                            | true, _ -> Error "MCP tools/call result field 'structuredContent' must be an object"

                        structured
                        |> Result.map (fun values ->
                            let parts = List.rev converted @ values
                            failed, if List.isEmpty parts then [ Text "{}" ] else parts)
                    | item :: tail ->
                        if item.ValueKind <> JsonValueKind.Object then
                            Error "MCP content items must be objects"
                        else
                            match stringProperty "type" item with
                            | Some "text" ->
                                match stringProperty "text" item with
                                | Some text -> convert (Text text :: converted) tail
                                | None -> Error "MCP text content requires string field 'text'"
                            | Some "image" ->
                                match stringProperty "data" item, stringProperty "mimeType" item with
                                | Some data, Some mediaType ->
                                    decodeImage maximumMediaBytes "MCP image" mediaType data
                                    |> Result.bind (fun bytes -> convert (Media(mediaType, bytes) :: converted) tail)
                                | _ -> Error "MCP image content requires string fields 'data' and 'mimeType'"
                            | Some "audio" ->
                                match stringProperty "data" item, stringProperty "mimeType" item with
                                | Some data, Some mediaType ->
                                    decodeAudio maximumMediaBytes "MCP audio" mediaType data
                                    |> Result.bind (fun bytes -> convert (Media(mediaType, bytes) :: converted) tail)
                                | _ -> Error "MCP audio content requires string fields 'data' and 'mimeType'"
                            | Some value -> Error(sprintf "unsupported MCP content type '%s'" value)
                            | None -> Error "MCP content items require string field 'type'"

                convert [] items

    let internal mountIdentity (options: McpMountOptions) =
        [ yield "prefix=" + options.prefix
          match options.auth with
          | Some(McpAuth.Environment name) -> yield "auth-env=" + name
          | Some(McpAuth.File path) -> yield "auth-file=" + path
          | None -> ()
          yield
              "discovery-ms="
              + options.discoveryTimeout.TotalMilliseconds.ToString("R", CultureInfo.InvariantCulture)
          yield
              "call-ms="
              + options.callTimeout.TotalMilliseconds.ToString("R", CultureInfo.InvariantCulture)
          match options.transport with
          | McpMountTransport.Stdio(maximum, command, arguments) ->
              yield "transport=stdio"
              yield "maximum=" + maximum.ToString(CultureInfo.InvariantCulture)
              yield "command=" + command

              for argument in arguments do
                  yield "argument=" + argument
          | McpMountTransport.Http(maximum, url) ->
              yield "transport=http"
              yield "maximum=" + maximum.ToString(CultureInfo.InvariantCulture)
              yield "url=" + url ]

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

    let private handler
        (limits: ContentLimits)
        (store: Store)
        (connection: Connection)
        (declaration: McpDiscovery.MountedDeclaration)
        =
        let definition =
            ToolDeclaration.create declaration.publicName declaration.description declaration.schema

        { declaration = definition
          prepare =
            fun _ call ->
                StrictJson.parseObject "MCP tool arguments" (ExactText.value call.arguments)
                |> Result.mapError (ToolContracts.diagnosticText declaration.publicName "invalid_arguments")
                |> Result.map (fun arguments ->
                    { summary = CallSummary.generic call
                      resources = CallResources.execution None
                      run =
                        fun _ cancellation ->
                            task {
                                // Runtime checks Session availability before execution.
                                cancellation.ThrowIfCancellationRequested()

                                try
                                    let! client = connection.Client cancellation

                                    let! response =
                                        client.call
                                            "tools/call"
                                            {| name = declaration.serverName
                                               arguments = arguments |}
                                            cancellation

                                    cancellation.ThrowIfCancellationRequested()

                                    match resultParts limits.maxReferencedBytes response with
                                    | Error reason -> return CallOutcome.Indeterminate(diagnostic limits reason)
                                    | Ok(failed, parts) ->
                                        let count = max 1 parts.Length

                                        let partLimits =
                                            { limits with
                                                maxPreviewUtf8Bytes = limits.maxPreviewUtf8Bytes / int64 count }

                                        let content =
                                            parts
                                            |> List.map (function
                                                | Text text ->
                                                    match
                                                        ExactText.tryCreate
                                                            (limits.maxInlineUtf8Bytes / int64 count)
                                                            text
                                                    with
                                                    | Ok text -> ContentPart.Text text
                                                    | Error _ ->
                                                        ContentPart.Reference(
                                                            store.CaptureContent(
                                                                partLimits,
                                                                "text/plain; charset=utf-8",
                                                                Utf8.encode text
                                                            )
                                                        )
                                                | Media(mediaType, bytes) ->
                                                    let reference = store.CaptureContent(partLimits, mediaType, bytes)

                                                    match store.ContentReference(ExactContentRef.digest reference) with
                                                    | Ok(Some _) -> ContentPart.Media reference
                                                    | _ -> ContentPart.Reference reference)

                                        match AgentContent.tryCreate limits content with
                                        | Ok content when failed -> return CallOutcome.Failed(Problem.create content)
                                        | Ok content -> return CallOutcome.Returned(Some content)
                                        | Error _ ->
                                            // Keep the returned payload identifiable even when its part structure exceeds presentation limits.
                                            let reference =
                                                store.CaptureContent(
                                                    limits,
                                                    "application/json",
                                                    Utf8.encode (response.GetRawText())
                                                )

                                            let content =
                                                AgentContent.tryCreate
                                                    { limits with
                                                        maxReferencedBytes = Int64.MaxValue }
                                                    [ ContentPart.Reference reference ]
                                                |> Result.defaultWith (fun error -> invalidOp (error.Message))

                                            if failed then
                                                return CallOutcome.Failed(Problem.create content)
                                            else
                                                return CallOutcome.Returned(Some content)
                                with :? McpSessionExpiredException as failure ->
                                    return CallOutcome.Refused(diagnostic limits failure.Message)
                            } }) }

    let internal mountClient
        limits
        store
        (options: McpMountOptions)
        (connect: unit -> McpClient)
        (cancellation: CancellationToken)
        =
        task {
            cancellation.ThrowIfCancellationRequested()
            let first = connect ()
            let! declarations = McpDiscovery.discoverClient options.prefix options.discoveryTimeout first cancellation
            let connection = Connection(options, connect, first)

            return
                { registrations = declarations |> List.map (handler limits store connection)
                  close = connection.Close }
        }

    let private credential auth =
        match auth with
        | None -> Ok None
        | Some(McpAuth.Environment name) ->
            Environment.GetEnvironmentVariable name
            |> Option.ofObj
            |> ResultWorkflow.ofOption "MCP credential environment variable is missing."
            |> Result.map Some
        | Some(McpAuth.File path) ->
            BoundedIO.readFile 16_384 "MCP credential file" path
            |> Utf8.decode
            |> _.Trim()
            |> Some
            |> Ok
        |> Result.bind McpHttpClient.validateCredential

    let private connect (options: McpMountOptions) () =
        match options.transport with
        | McpMountTransport.Stdio(maximum, command, arguments) ->
            McpStdioTransport.stdioTransport maximum command arguments
            |> McpJsonRpcClient.connect options.callTimeout
        | McpMountTransport.Http(maximum, url) ->
            McpHttpClient.connectHttp options.callTimeout maximum url (fun () ->
                credential options.auth |> Result.defaultWith (InvalidDataException >> raise))

    let mount
        limits
        store
        (options: McpMountOptions)
        (cancellation: CancellationToken)
        : Task<Result<MountedTools, string>> =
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
                    let! mounted = mountClient limits store options (connect options) cancellation
                    return Ok mounted
            with
            | :? OperationCanceledException as failure when
                cancellation.IsCancellationRequested && failure.CancellationToken = cancellation
                ->
                return raise failure
            // boundary: MCP mount converts discovery, transport, or auth startup exceptions into configuration Error.
            | failure -> return Error failure.Message
        }
