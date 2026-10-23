namespace Galatea.App

open System
open System.Runtime.ExceptionServices
open System.Text.Json
open System.Threading
open System.Threading.Tasks

module internal McpDiscovery =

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

    let internal decodeImage maximumBytes label mediaType encoded =
        decodeMedia
            maximumBytes
            label
            (fun media -> List.contains media [ "image/png"; "image/jpeg"; "image/gif"; "image/webp" ])
            mediaType
            encoded

    let internal decodeAudio maximumBytes label mediaType encoded =
        decodeMedia
            maximumBytes
            label
            (fun media -> List.contains media [ "audio/wav"; "audio/mpeg"; "audio/ogg"; "audio/flac" ])
            mediaType
            encoded

    type internal MountedDeclaration =
        { publicName: string
          description: string
          schema: string
          serverName: string }

    let private nextCursor methodName (response: JsonElement) =
        match response.TryGetProperty "nextCursor" with
        | false, _ -> None
        | true, cursor ->
            match JsonValue.tryString cursor with
            | Some value -> Some value
            | None -> invalidOp (sprintf "mcp %s response nextCursor must be a string" methodName)

    [<Literal>]
    let private maxListPages = 256

    [<Literal>]
    let private maxListItems = 4096

    let private cursorForError (cursor: string) =
        if UnicodeText.scalarCount cursor > 80 then
            UnicodeText.prefixScalars 80 cursor + "..."
        else
            cursor

    let internal listAll (client: McpClient) (methodName: string) (arrayName: string) : Task<JsonElement list> =
        task {
            let items = ResizeArray<JsonElement>()
            let mutable cursor = None
            let mutable seenCursors = Set.empty<string>
            let mutable pages = 0
            let mutable more = true

            while more do
                if pages >= maxListPages then
                    failwithf "mcp %s pagination exceeded %d pages" methodName maxListPages

                let parameters =
                    match cursor with
                    | None -> McpJsonRpcClient.emptyObj
                    | Some value ->
                        seenCursors <- Set.add value seenCursors
                        box {| cursor = value |} |> nonNull

                pages <- pages + 1
                let! response = client.call methodName parameters CancellationToken.None

                if response.ValueKind <> JsonValueKind.Object then
                    invalidOp (sprintf "mcp %s result must be a JSON object" methodName)

                match response.TryGetProperty arrayName with
                | true, values when values.ValueKind = JsonValueKind.Array ->
                    for value in values.EnumerateArray() do
                        if items.Count >= maxListItems then
                            failwithf "mcp %s pagination exceeded %d items" methodName maxListItems

                        items.Add(value.Clone())
                | false, _ -> invalidOp (sprintf "mcp %s response is missing array '%s'" methodName arrayName)
                | true, _ -> invalidOp (sprintf "mcp %s response field '%s' must be an array" methodName arrayName)

                match nextCursor methodName response with
                | Some value when Set.contains value seenCursors ->
                    failwithf "mcp %s pagination repeated cursor '%s'" methodName (cursorForError value)
                | Some value -> cursor <- Some value
                | None -> more <- false

            return List.ofSeq items
        }

    let private namespaced prefix serverName =
        let publicName = prefix + "_" + serverName

        if
            not (
                (publicName.Length > 0
                 && publicName.Length <= 64
                 && publicName
                    |> Seq.forall (fun value -> Char.IsAsciiLetterOrDigit value || value = '_' || value = '-'))
            )
        then
            invalidOp (
                sprintf
                    "MCP tool name '%s' cannot be published: model-facing names must match [a-zA-Z0-9_-]{1,64}"
                    publicName
            )

        publicName

    let private declaration prefix (value: JsonElement) =
        let advertisedName =
            if value.ValueKind = JsonValueKind.Object then
                match value.TryGetProperty "name" with
                | true, name -> JsonValue.tryString name |> Option.filter (String.IsNullOrWhiteSpace >> not)
                | _ -> None
            else
                None

        let label =
            match advertisedName with
            | Some name -> sprintf "MCP tool '%s_%s' declaration" prefix name
            | None -> sprintf "MCP tool declaration under prefix '%s'" prefix

        let parsed =
            match MachineJson.parseObject label (value.GetRawText()) with
            | Ok parsed -> parsed
            | Error reason -> invalidOp reason

        let serverName =
            match parsed.TryGetProperty "name" with
            | true, name ->
                JsonValue.tryString name
                |> Option.filter (String.IsNullOrWhiteSpace >> not)
                |> Option.defaultWith (fun () ->
                    invalidOp (sprintf "MCP prefix '%s' advertised a tool without a non-blank name" prefix))
            | _ -> invalidOp (sprintf "MCP prefix '%s' advertised a tool without a non-blank name" prefix)

        let publicName = namespaced prefix serverName

        let description =
            match parsed.TryGetProperty "description" with
            | true, text ->
                JsonValue.stringOr
                    (fun () -> invalidOp (sprintf "MCP tool '%s' description must be a string" publicName))
                    text
            | false, _ -> serverName

        let schema =
            match parsed.TryGetProperty "inputSchema" with
            | true, schema when schema.ValueKind = JsonValueKind.Object -> schema.GetRawText()
            | false, _ -> invalidOp (sprintf "MCP tool '%s' is missing inputSchema" publicName)
            | true, _ -> invalidOp (sprintf "MCP tool '%s' inputSchema must be a JSON object" publicName)

        { publicName = publicName
          description = description
          schema = schema
          serverName = serverName }

    // A failed or expired setup disposes the client and reports the original failure.
    let private bounded (timeout: TimeSpan) (client: McpClient) (work: Task<'value>) : Task<'value> =
        task {
            if timeout <= TimeSpan.Zero then
                invalidArg (nameof timeout) "MCP discovery timeout must be positive"

            try
                return! work.WaitAsync timeout
            with error ->
                let original = ExceptionDispatchInfo.Capture error

                work.ContinueWith(
                    (fun (pending: Task<'value>) -> pending.Exception |> ignore),
                    TaskContinuationOptions.OnlyOnFaulted
                )
                |> ignore

                try
                    client.dispose ()
                with _ ->
                    ()

                original.Throw()
                return raise error
        }

    let private handshake (client: McpClient) =
        task {
            let! initialized =
                client.call
                    "initialize"
                    {| protocolVersion = McpHandshake.protocolVersion
                       capabilities = McpJsonRpcClient.emptyObj
                       clientInfo = {| name = "galatea"; version = "1" |} |}
                    CancellationToken.None

            let capabilities = McpHandshake.validateInitializeResult initialized
            do! client.notify "notifications/initialized" McpJsonRpcClient.emptyObj
            return capabilities
        }

    /// Starts a session on a replacement connection. The mounted catalog stays frozen.
    let internal initialize (timeout: TimeSpan) (client: McpClient) : Task<unit> =
        bounded
            timeout
            client
            (task {
                let! _ = handshake client
                return ()
            })

    let internal discoverClient
        (prefix: string)
        (timeout: TimeSpan)
        (client: McpClient)
        : Task<MountedDeclaration list> =
        bounded
            timeout
            client
            (task {
                let! capabilities = handshake client

                let! values =
                    if capabilities.TryGetProperty("tools") |> fst then
                        listAll client "tools/list" "tools"
                    else
                        Task.FromResult<JsonElement list> []

                let declarations = values |> List.map (declaration prefix)

                declarations
                |> List.countBy _.publicName
                |> List.tryFind (fun (_, count) -> count > 1)
                |> Option.iter (fun (name, _) -> invalidOp (sprintf "MCP mount discovered duplicate tool '%s'" name))

                return declarations
            })
