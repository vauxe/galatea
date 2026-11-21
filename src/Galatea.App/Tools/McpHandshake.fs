namespace Galatea.App.Tools

open System.Text.Json
open Galatea.App.Common

module internal McpHandshake =

    open ResultWorkflow

    // The MCP revision advertised in `initialize` is also sent as the `MCP-Protocol-Version` HTTP header.
    [<Literal>]
    let internal protocolVersion = "2025-11-25"

    let internal validateInitializeResult (initRes: JsonElement) =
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
