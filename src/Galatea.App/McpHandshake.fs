namespace Galatea.App

open System.Text.Json

module internal McpHandshake =

    // The MCP revision advertised in `initialize` is also sent as the `MCP-Protocol-Version` HTTP header.
    [<Literal>]
    let internal protocolVersion = "2025-11-25"

    let internal validateInitializeResult (initRes: JsonElement) =
        if initRes.ValueKind <> JsonValueKind.Object then
            invalidOp "mcp initialize result must be a JSON object"

        match initRes.TryGetProperty "protocolVersion" with
        | true, version when
            version.ValueKind = JsonValueKind.String
            && version.GetString() = protocolVersion
            ->
            ()
        | _ -> invalidOp (sprintf "mcp server did not negotiate protocol version %s" protocolVersion)

        let capabilities =
            match initRes.TryGetProperty "capabilities" with
            | true, value when value.ValueKind = JsonValueKind.Object -> value
            | false, _ -> invalidOp "mcp initialize result is missing object 'capabilities'"
            | true, _ -> invalidOp "mcp initialize result field 'capabilities' must be an object"

        let serverInfo =
            match initRes.TryGetProperty "serverInfo" with
            | true, value when value.ValueKind = JsonValueKind.Object -> value
            | false, _ -> invalidOp "mcp initialize result is missing object 'serverInfo'"
            | true, _ -> invalidOp "mcp initialize result field 'serverInfo' must be an object"

        let requireServerInfoString (name: string) =
            match serverInfo.TryGetProperty name with
            | true, value when value.ValueKind = JsonValueKind.String -> ()
            | _ -> invalidOp (sprintf "mcp initialize serverInfo.%s must be a string" name)

        requireServerInfoString "name"
        requireServerInfoString "version"

        match capabilities.TryGetProperty "tools" with
        | false, _ -> ()
        | true, value when value.ValueKind = JsonValueKind.Object -> ()
        | true, _ -> invalidOp "mcp initialize capability 'tools' must be an object"

        capabilities
