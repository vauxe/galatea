namespace Galatea.App

open System
open System.IO
open System.Diagnostics
open System.Collections.Generic
open System.Collections.Concurrent
open System.Net.Http
open System.Runtime.ExceptionServices
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

module internal McpDiscovery =

    type internal Client = McpProtocol.Client
    type internal SessionExpiredException = McpProtocol.SessionExpiredException

    let internal stdioTransport = McpProtocol.stdioTransport
    let internal connect = McpProtocol.connect
    let internal protocolVersion = McpProtocol.protocolVersion
    let internal validateInitializeResult = McpProtocol.validateInitializeResult
    let internal emptyObj = McpProtocol.emptyObj
    let internal connectHttp = McpProtocol.connectHttp

    let internal parseArguments (argsJson: string) : Result<JsonElement, string> =
        MachineJson.parseObject "MCP tool arguments" argsJson

    // The server is owner-trusted to run, but its bytes are untrusted. A mapped result stays complete or the exact raw
    // response is retained as JSON. Binary media has a hard ingest bound; invalid or oversized media makes only the
    // mapped representation unavailable and never becomes truncated evidence.
    [<Literal>]
    let internal maxImageBytes = 8388608 // 8 MiB per decoded image

    let internal decodeImage (label: string) (mediaType: string) (encoded: string) : Result<byte[], string> =
        if not (Format.isImageMediaType mediaType) then
            Error(sprintf "%s has unsupported media type: %s" label mediaType)
        elif encoded.Length > maxImageBytes / 3 * 4 + 8 then
            Error(sprintf "%s exceeded the 8 MiB ingest bound" label)
        else
            try
                let bytes = Convert.FromBase64String encoded

                if bytes.Length <= maxImageBytes then
                    Ok bytes
                else
                    Error(sprintf "%s exceeded the 8 MiB ingest bound" label)
            with :? FormatException ->
                Error(sprintf "%s contained invalid base64" label)

    // ---- mounting ----

    [<RequireQualifiedAccess>]
    type internal MountedOperation =
        | ToolCall of serverName: string
        | Resources
        | Prompts

    type internal MountedDeclaration =
        { publicName: string
          description: string
          schema: string
          implementationId: string
          operation: MountedOperation }

    // ---- resources + prompts (each a dual-mode tool: {} → list; typed args → read/get) ----

    type internal ResourceRequest =
        | ListResources
        | ReadResource of uri: string

    type internal PromptRequest =
        | ListPrompts
        | GetPrompt of name: string * arguments: JsonElement option

    let internal parseRequestObject (label: string) (raw: string) parse =
        match MachineJson.parseObject (label + " arguments") raw with
        | Ok root -> parse root
        | Error reason -> Error reason

    let internal parseResourceRequest args =
        parseRequestObject "MCP resource" args (fun root ->
            let fields = root.EnumerateObject() |> Seq.toList

            match fields with
            | [] -> Ok ListResources
            | [ field ] when field.Name = "uri" && field.Value.ValueKind = JsonValueKind.String ->
                let uri = field.Value.GetString()

                if String.IsNullOrWhiteSpace uri then
                    Error "MCP resource uri must be non-blank"
                else
                    Ok(ReadResource uri)
            | _ -> Error "MCP resource arguments must be {} or {\"uri\": <non-blank string>}")

    let internal parsePromptRequest args =
        parseRequestObject "MCP prompt" args (fun root ->
            let fields = root.EnumerateObject() |> Seq.toList

            if List.isEmpty fields then
                Ok ListPrompts
            elif
                fields
                |> List.exists (fun field -> field.Name <> "name" && field.Name <> "arguments")
            then
                Error "MCP prompt arguments contain an unknown field"
            else
                match root.TryGetProperty "name" with
                | true, nameValue when nameValue.ValueKind = JsonValueKind.String ->
                    let name = nameValue.GetString()

                    if String.IsNullOrWhiteSpace name then
                        Error "MCP prompt name must be non-blank"
                    else
                        match root.TryGetProperty "arguments" with
                        | false, _ -> Ok(GetPrompt(name, None))
                        | true, arguments when arguments.ValueKind = JsonValueKind.Object ->
                            if
                                arguments.EnumerateObject()
                                |> Seq.forall (fun property -> property.Value.ValueKind = JsonValueKind.String)
                            then
                                Ok(GetPrompt(name, Some(arguments.Clone())))
                            else
                                Error "MCP prompt argument values must be strings"
                        | true, _ -> Error "MCP prompt arguments.arguments must be a JSON object"
                | _ -> Error "MCP prompt arguments must be {} or contain a non-blank string name")

    let internal strElem (el: JsonElement) (name: string) : string =
        match el.TryGetProperty name with
        | true, v when v.ValueKind = JsonValueKind.String -> v.GetString()
        | _ -> ""

    let internal listItemsText (items: JsonElement list) (format: JsonElement -> string) =
        if List.isEmpty items then
            "(none)"
        else
            items |> List.map format |> String.concat "\n"

    let internal nextCursor methodName (res: JsonElement) =
        match res.TryGetProperty "nextCursor" with
        | false, _ -> None
        | true, cursor when cursor.ValueKind = JsonValueKind.String -> Some(cursor.GetString())
        | true, _ -> invalidOp (sprintf "mcp %s response nextCursor must be a string" methodName)

    [<Literal>]
    let internal maxListPages = 256

    [<Literal>]
    let internal maxListItems = 4096

    let internal cursorForError (cursor: string) =
        if Format.scalarCount cursor > 80 then
            Format.prefixScalars 80 cursor + "..."
        else
            cursor

    let internal listAll (c: Client) (methodName: string) (arrName: string) : Task<JsonElement list> =
        task {
            let items = ResizeArray<JsonElement>()
            let mutable cursor = None
            let mutable seenCursors = Set.empty<string>
            let mutable pages = 0
            let mutable go = true

            while go do
                if pages >= maxListPages then
                    failwithf "mcp %s pagination exceeded %d pages" methodName maxListPages

                let params' =
                    match cursor with
                    | None -> emptyObj
                    | Some cur ->
                        // `cursor` was proven unseen at receive time below before being adopted.
                        seenCursors <- Set.add cur seenCursors
                        box {| cursor = cur |}

                pages <- pages + 1

                let! res = c.call methodName params'

                if res.ValueKind <> JsonValueKind.Object then
                    invalidOp (sprintf "mcp %s result must be a JSON object" methodName)

                match res.TryGetProperty arrName with
                | true, arr when arr.ValueKind = JsonValueKind.Array ->
                    for x in arr.EnumerateArray() do
                        if items.Count >= maxListItems then
                            failwithf "mcp %s pagination exceeded %d items" methodName maxListItems

                        items.Add(x.Clone())
                | false, _ -> invalidOp (sprintf "mcp %s response is missing array '%s'" methodName arrName)
                | true, _ -> invalidOp (sprintf "mcp %s response field '%s' must be an array" methodName arrName)

                match nextCursor methodName res with
                | Some cur when Set.contains cur seenCursors ->
                    failwithf "mcp %s pagination repeated cursor '%s'" methodName (cursorForError cur)
                | Some cur -> cursor <- Some cur
                | None -> go <- false

            return List.ofSeq items
        }

    let internal namespaced prefix (toolName: string) =
        let fullName = prefix + "_" + toolName

        if not (Format.isValidToolName fullName) then
            invalidOp (
                sprintf
                    "MCP tool name '%s' cannot be published: model-facing names must match [a-zA-Z0-9_-]{1,64}"
                    fullName
            )

        fullName

    // No declaration escapes until initialize and every advertised list have completed. Any failure closes the client,
    // so one complete validated snapshot defines the mounted surface.
    let internal discoverClient
        (prefix: string)
        (timeout: TimeSpan)
        (c: Client)
        : Task<MountedDeclaration list * Client> =
        task {
            if timeout <= TimeSpan.Zero then
                invalidArg (nameof timeout) "MCP discovery timeout must be positive"

            let handshake: Task<MountedDeclaration list> =
                task {
                    let! initRes =
                        c.call
                            "initialize"
                            {| protocolVersion = protocolVersion
                               capabilities = emptyObj
                               clientInfo = {| name = "galatea"; version = "1" |} |}

                    let capabilities = validateInitializeResult initRes

                    do! c.notify "notifications/initialized" emptyObj

                    // Which optional capabilities the server advertises (resources / prompts).
                    let hasCap (name: string) =
                        capabilities.TryGetProperty(name) |> fst

                    let! toolEls =
                        if hasCap "tools" then
                            listAll c "tools/list" "tools"
                        else
                            Task.FromResult []

                    let toolDeclarations =
                        toolEls
                        |> List.map (fun el ->
                            let advertisedName =
                                if el.ValueKind = JsonValueKind.Object then
                                    match el.TryGetProperty "name" with
                                    | true, name when
                                        name.ValueKind = JsonValueKind.String
                                        && not (String.IsNullOrWhiteSpace(name.GetString()))
                                        ->
                                        Some(name.GetString())
                                    | _ -> None
                                else
                                    None

                            let declarationKind =
                                match advertisedName with
                                | Some name -> sprintf "MCP tool '%s_%s' declaration" prefix name
                                | None -> sprintf "MCP tool declaration under prefix '%s'" prefix

                            let declaration =
                                match MachineJson.parseObject declarationKind (el.GetRawText()) with
                                | Ok value -> value
                                | Error reason -> invalidOp reason

                            let toolName =
                                match declaration.TryGetProperty "name" with
                                | true, n when
                                    n.ValueKind = JsonValueKind.String
                                    && not (String.IsNullOrWhiteSpace(n.GetString()))
                                    ->
                                    n.GetString()
                                | _ ->
                                    invalidOp (
                                        sprintf "MCP prefix '%s' advertised a tool without a non-blank name" prefix
                                    )

                            let fullName = namespaced prefix toolName

                            let desc =
                                match declaration.TryGetProperty "description" with
                                | true, d when d.ValueKind = JsonValueKind.String -> d.GetString()
                                | false, _ -> toolName
                                | true, _ -> invalidOp (sprintf "MCP tool '%s' description must be a string" fullName)

                            // inputSchema is the model-visible contract, not optional decoration. The complete
                            // declaration was already checked recursively, so retain its exact schema bytes.
                            let schema =
                                match declaration.TryGetProperty "inputSchema" with
                                | false, _ -> invalidOp (sprintf "MCP tool '%s' is missing inputSchema" fullName)
                                | true, value when value.ValueKind = JsonValueKind.Object -> value.GetRawText()
                                | true, _ ->
                                    invalidOp (sprintf "MCP tool '%s' inputSchema must be a JSON object" fullName)

                            { publicName = fullName
                              description = desc
                              schema = schema
                              implementationId = sprintf "mcp/%s/%s/tool/%s:v1" protocolVersion prefix toolName
                              operation = MountedOperation.ToolCall toolName })

                    // resources / prompts: one dual-mode tool each, added only if the server advertised the MCP capability
                    let resourceDeclarations =
                        if hasCap "resources" then
                            [ { publicName = namespaced prefix "resource"
                                description =
                                  "This server's resources. Use {} to list them (uri — name), or provide a uri to read one."
                                schema =
                                  """{"oneOf":[{"type":"object","properties":{},"additionalProperties":false},{"type":"object","properties":{"uri":{"type":"string","pattern":"\\S"}},"required":["uri"],"additionalProperties":false}]}"""
                                implementationId = sprintf "mcp/%s/%s/resources:v1" protocolVersion prefix
                                operation = MountedOperation.Resources } ]
                        else
                            []

                    let promptDeclarations =
                        if hasCap "prompts" then
                            [ { publicName = namespaced prefix "prompt"
                                description =
                                  "This server's prompts. Use {} to list them (name — description), or provide a name and optional arguments object to get one."
                                schema =
                                  """{"oneOf":[{"type":"object","properties":{},"additionalProperties":false},{"type":"object","properties":{"name":{"type":"string","pattern":"\\S"},"arguments":{"type":"object","additionalProperties":{"type":"string"}}},"required":["name"],"additionalProperties":false}]}"""
                                implementationId = sprintf "mcp/%s/%s/prompts:v1" protocolVersion prefix
                                operation = MountedOperation.Prompts } ]
                        else
                            []

                    let declarations = toolDeclarations @ resourceDeclarations @ promptDeclarations

                    declarations
                    |> List.countBy _.publicName
                    |> List.tryFind (fun (_, count) -> count > 1)
                    |> Option.iter (fun (name, _) ->
                        invalidOp (sprintf "MCP mount discovered duplicate tool '%s'" name))

                    return declarations
                }

            try
                let! entries = handshake.WaitAsync timeout
                return entries, c
            with error ->
                let original = ExceptionDispatchInfo.Capture error

                handshake.ContinueWith(
                    (fun (h: Task<MountedDeclaration list>) -> h.Exception |> ignore),
                    TaskContinuationOptions.OnlyOnFaulted
                )
                |> ignore // observe a handshake abandoned by the timeout

                try
                    c.dispose () // kill the process → the reader ends and the abandoned handshake errors on transport close
                with _ ->
                    () // cleanup cannot replace the concrete handshake failure reported by the startup boundary

                original.Throw()
                return Unchecked.defaultof<MountedDeclaration list * Client>
        }

// ---- durable action adaptation ----
