namespace Galatea.App

open System
open System.Runtime.ExceptionServices
open System.Text.Json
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
        decodeMedia maximumBytes label Format.isImageMediaType mediaType encoded

    let internal decodeAudio maximumBytes label mediaType encoded =
        decodeMedia maximumBytes label Format.isAudioMediaType mediaType encoded

    type internal MountedDeclaration =
        { publicName: string
          description: string
          schema: string
          serverName: string }

    let private nextCursor methodName (response: JsonElement) =
        match response.TryGetProperty "nextCursor" with
        | false, _ -> None
        | true, cursor when cursor.ValueKind = JsonValueKind.String -> Some(cursor.GetString())
        | true, _ -> invalidOp (sprintf "mcp %s response nextCursor must be a string" methodName)

    [<Literal>]
    let private maxListPages = 256

    [<Literal>]
    let private maxListItems = 4096

    let private cursorForError (cursor: string) =
        if Format.scalarCount cursor > 80 then
            Format.prefixScalars 80 cursor + "..."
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
                        box {| cursor = value |}

                pages <- pages + 1
                let! response = client.call methodName parameters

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

        if not (Format.isValidToolName publicName) then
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
                | true, name when
                    name.ValueKind = JsonValueKind.String
                    && not (String.IsNullOrWhiteSpace(name.GetString()))
                    ->
                    Some(name.GetString())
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
            | true, name when
                name.ValueKind = JsonValueKind.String
                && not (String.IsNullOrWhiteSpace(name.GetString()))
                ->
                name.GetString()
            | _ -> invalidOp (sprintf "MCP prefix '%s' advertised a tool without a non-blank name" prefix)

        let publicName = namespaced prefix serverName

        let description =
            match parsed.TryGetProperty "description" with
            | true, text when text.ValueKind = JsonValueKind.String -> text.GetString()
            | false, _ -> serverName
            | true, _ -> invalidOp (sprintf "MCP tool '%s' description must be a string" publicName)

        let schema =
            match parsed.TryGetProperty "inputSchema" with
            | true, schema when schema.ValueKind = JsonValueKind.Object -> schema.GetRawText()
            | false, _ -> invalidOp (sprintf "MCP tool '%s' is missing inputSchema" publicName)
            | true, _ -> invalidOp (sprintf "MCP tool '%s' inputSchema must be a JSON object" publicName)

        { publicName = publicName
          description = description
          schema = schema
          serverName = serverName }

    let internal discoverClient
        (prefix: string)
        (timeout: TimeSpan)
        (client: McpClient)
        : Task<MountedDeclaration list * McpClient> =
        task {
            if timeout <= TimeSpan.Zero then
                invalidArg (nameof timeout) "MCP discovery timeout must be positive"

            let handshake: Task<MountedDeclaration list> =
                task {
                    let! initialized =
                        client.call
                            "initialize"
                            {| protocolVersion = McpHandshake.protocolVersion
                               capabilities = McpJsonRpcClient.emptyObj
                               clientInfo = {| name = "galatea"; version = "1" |} |}

                    let capabilities = McpHandshake.validateInitializeResult initialized
                    do! client.notify "notifications/initialized" McpJsonRpcClient.emptyObj

                    let! values =
                        if capabilities.TryGetProperty("tools") |> fst then
                            listAll client "tools/list" "tools"
                        else
                            Task.FromResult<JsonElement list> []

                    let declarations = values |> List.map (declaration prefix)

                    declarations
                    |> List.countBy _.publicName
                    |> List.tryFind (fun (_, count) -> count > 1)
                    |> Option.iter (fun (name, _) ->
                        invalidOp (sprintf "MCP mount discovered duplicate tool '%s'" name))

                    return declarations
                }

            try
                let! declarations = handshake.WaitAsync timeout
                return declarations, client
            with error ->
                let original = ExceptionDispatchInfo.Capture error

                handshake.ContinueWith(
                    (fun (pending: Task<MountedDeclaration list>) -> pending.Exception |> ignore),
                    TaskContinuationOptions.OnlyOnFaulted
                )
                |> ignore

                try
                    client.dispose ()
                with _ ->
                    ()

                original.Throw()
                return Unchecked.defaultof<MountedDeclaration list * McpClient>
        }
