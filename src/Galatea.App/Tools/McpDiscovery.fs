namespace Galatea.App.Tools

open System
open System.IO
open System.Runtime.ExceptionServices
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.App.Common

module internal McpDiscovery =

    open ResultWorkflow

    // The MCP revision advertised in `initialize` is also sent as the `MCP-Protocol-Version` HTTP header.
    [<Literal>]
    let internal protocolVersion = "2025-11-25"

    let private validateInitializeResult (initRes: JsonElement) =
        result {
            do! check (initRes.ValueKind = JsonValueKind.Object) "mcp initialize result must be a JSON object"

            do!
                match initRes.TryGetProperty "protocolVersion" with
                | true, version when StrictJson.text version = Some protocolVersion -> Ok()
                | _ -> Error(sprintf "mcp server did not negotiate protocol version %s" protocolVersion)

            let objectField name =
                match initRes.TryGetProperty(name: string) with
                | true, value when value.ValueKind = JsonValueKind.Object -> Ok value
                | false, _ -> Error(sprintf "mcp initialize result is missing object '%s'" name)
                | true, _ -> Error(sprintf "mcp initialize result field '%s' must be an object" name)

            let! capabilities = objectField "capabilities"
            let! serverInfo = objectField "serverInfo"

            for name in [ "name"; "version" ] do
                do!
                    match serverInfo.TryGetProperty name with
                    | true, value when value.ValueKind = JsonValueKind.String -> Ok()
                    | _ -> Error(sprintf "mcp initialize serverInfo.%s must be a string" name)

            do!
                match capabilities.TryGetProperty "tools" with
                | false, _ -> Ok()
                | true, value when value.ValueKind = JsonValueKind.Object -> Ok()
                | true, _ -> Error "mcp initialize capability 'tools' must be an object"

            return capabilities
        }

    /// Largest advertised input schema accepted from an MCP server.
    let private schemaByteLimit = 65_536L

    type internal MountedDeclaration =
        { publicName: string
          description: string
          schema: string
          serverName: string }

    /// The advertised input schema as JSON text.
    let internal schemaText (declaration: MountedDeclaration) = declaration.schema

    let private nextCursor methodName (response: JsonElement) =
        match response.TryGetProperty "nextCursor" with
        | false, _ -> Ok None
        | true, cursor ->
            match StrictJson.text cursor with
            | Some value -> Ok(Some value)
            | None -> Error(sprintf "mcp %s response nextCursor must be a string" methodName)

    let private page methodName arrayName (response: JsonElement) =
        result {
            do!
                check
                    (response.ValueKind = JsonValueKind.Object)
                    (sprintf "mcp %s result must be a JSON object" methodName)

            let! values =
                match response.TryGetProperty(arrayName: string) with
                | true, values when values.ValueKind = JsonValueKind.Array -> Ok(values.EnumerateArray() |> Seq.toList)
                | false, _ -> Error(sprintf "mcp %s response is missing array '%s'" methodName arrayName)
                | true, _ -> Error(sprintf "mcp %s response field '%s' must be an array" methodName arrayName)

            let! cursor = nextCursor methodName response
            return values, cursor
        }

    [<Literal>]
    let private maxListPages = 256

    [<Literal>]
    let private maxListItems = 4096

    let private cursorForError (cursor: string) =
        if UnicodeText.scalarCount cursor > 80 then
            UnicodeText.prefixScalars 80 cursor + "..."
        else
            cursor

    let internal listAll
        (client: McpClient)
        (methodName: string)
        (arrayName: string)
        (cancellation: CancellationToken)
        : Task<JsonElement list> =
        task {
            let items = ResizeArray<JsonElement>()
            let mutable cursor = None
            let mutable seenCursors = Set.empty<string>
            let mutable pages = 0
            let mutable more = true

            while more do
                cancellation.ThrowIfCancellationRequested()

                if pages >= maxListPages then
                    raise (InvalidDataException(sprintf "mcp %s pagination exceeded %d pages" methodName maxListPages))

                let parameters =
                    match cursor with
                    | None -> McpJsonRpcClient.emptyObj
                    | Some value ->
                        seenCursors <- Set.add value seenCursors
                        box {| cursor = value |} |> nonNull

                pages <- pages + 1
                let! response = client.call methodName parameters cancellation

                let values, next =
                    page methodName arrayName response
                    |> Result.defaultWith (InvalidDataException >> raise)

                for value in values do
                    if items.Count >= maxListItems then
                        raise (
                            InvalidDataException(sprintf "mcp %s pagination exceeded %d items" methodName maxListItems)
                        )

                    items.Add(value.Clone())

                match next with
                | Some value when Set.contains value seenCursors ->
                    raise (
                        InvalidDataException(
                            sprintf "mcp %s pagination repeated cursor '%s'" methodName (cursorForError value)
                        )
                    )
                | Some value -> cursor <- Some value
                | None -> more <- false

            return List.ofSeq items
        }

    let private namespaced prefix serverName =
        let publicName = prefix + "__" + serverName

        if
            publicName.Length > 0
            && publicName.Length <= 64
            && publicName
               |> Seq.forall (fun value -> Char.IsAsciiLetterOrDigit value || value = '_' || value = '-')
        then
            Ok publicName
        else
            Error(
                sprintf
                    "MCP tool name '%s' cannot be published: model-facing names must match [a-zA-Z0-9_-]{1,64}"
                    publicName
            )

    let private declaration prefix (value: JsonElement) =
        let advertisedName =
            if value.ValueKind = JsonValueKind.Object then
                match value.TryGetProperty "name" with
                | true, name -> StrictJson.text name |> Option.filter (String.IsNullOrWhiteSpace >> not)
                | _ -> None
            else
                None

        let label =
            match advertisedName with
            | Some name -> sprintf "MCP tool '%s__%s' declaration" prefix name
            | None -> sprintf "MCP tool declaration under prefix '%s'" prefix

        result {
            let! parsed = StrictJson.parseObject label (value.GetRawText())

            let serverName =
                match parsed.TryGetProperty "name" with
                | true, name -> StrictJson.text name |> Option.filter (String.IsNullOrWhiteSpace >> not)
                | _ -> None

            let! serverName =
                serverName
                |> ofOption (sprintf "MCP prefix '%s' advertised a tool without a non-blank name" prefix)

            let! publicName = namespaced prefix serverName

            let! description =
                match parsed.TryGetProperty "description" with
                | true, text ->
                    match StrictJson.text text with
                    | Some value -> Ok value
                    | None -> Error(sprintf "MCP tool '%s' description must be a string" publicName)
                | false, _ -> Ok serverName

            let! schema =
                match parsed.TryGetProperty "inputSchema" with
                | true, schema when schema.ValueKind = JsonValueKind.Object -> Ok(schema.GetRawText())
                | false, _ -> Error(sprintf "MCP tool '%s' is missing inputSchema" publicName)
                | true, _ -> Error(sprintf "MCP tool '%s' inputSchema must be a JSON object" publicName)

            let! schema =
                if int64 (Utf8.byteCount schema) <= schemaByteLimit then
                    Ok schema
                else
                    Error(sprintf "MCP tool '%s' inputSchema exceeds the schema size limit" publicName)

            return
                { publicName = publicName
                  description = description
                  schema = schema
                  serverName = serverName }
        }

    let private declarations prefix values =
        result {
            let! declarations = traverse (declaration prefix) values

            do!
                match
                    declarations
                    |> List.countBy _.publicName
                    |> List.tryFind (fun (_, count) -> count > 1)
                with
                | Some(name, _) -> Error(sprintf "MCP mount discovered duplicate tool '%s'" name)
                | None -> Ok()

            return declarations
        }

    // A failed or expired setup disposes the client and reports the original failure.
    let private bounded
        (timeout: TimeSpan)
        (client: McpClient)
        (cancellation: CancellationToken)
        (work: Task<'value>)
        : Task<'value> =
        task {
            if timeout <= TimeSpan.Zero then
                invalidArg (nameof timeout) "MCP discovery timeout must be positive"

            try
                let! value = work.WaitAsync(timeout, cancellation)
                cancellation.ThrowIfCancellationRequested()
                return value
            with error ->
                let original = ExceptionDispatchInfo.Capture error

                work.ContinueWith(
                    (fun (pending: Task<'value>) -> pending.Exception |> ignore),
                    TaskContinuationOptions.OnlyOnFaulted
                )
                |> ignore

                let! failures = ResourceCleanup.close ResourceCleanup.timeout [ "MCP setup", client.dispose ]

                if not failures.IsEmpty then
                    raise (AggregateException(error, IOException(String.concat "\n" failures)))

                original.Throw()
                return raise error
        }

    let handshake
        (call: string -> obj -> CancellationToken -> Task<JsonElement>)
        notify
        (cancellation: CancellationToken)
        =
        task {
            let! initialized =
                call
                    "initialize"
                    {| protocolVersion = protocolVersion
                       capabilities = McpJsonRpcClient.emptyObj
                       clientInfo = {| name = "galatea"; version = "1" |} |}
                    cancellation

            cancellation.ThrowIfCancellationRequested()

            let capabilities =
                validateInitializeResult initialized
                |> Result.defaultWith (InvalidDataException >> raise)

            do! notify "notifications/initialized" McpJsonRpcClient.emptyObj cancellation
            return capabilities
        }

    /// Starts a session on a replacement connection. The mounted catalog stays frozen.
    let internal initialize (timeout: TimeSpan) (client: McpClient) (cancellation: CancellationToken) : Task<unit> =
        bounded
            timeout
            client
            cancellation
            (task {
                let! _ = handshake client.call (fun method parameters _ -> client.notify method parameters) cancellation
                return ()
            })

    let internal discoverClient
        (prefix: string)
        (timeout: TimeSpan)
        (client: McpClient)
        (cancellation: CancellationToken)
        : Task<MountedDeclaration list> =
        bounded
            timeout
            client
            cancellation
            (task {
                let! capabilities =
                    handshake client.call (fun method parameters _ -> client.notify method parameters) cancellation

                let! values =
                    if capabilities.TryGetProperty("tools") |> fst then
                        listAll client "tools/list" "tools" cancellation
                    else
                        Task.FromResult<JsonElement list> []

                return declarations prefix values |> Result.defaultWith (InvalidDataException >> raise)
            })
