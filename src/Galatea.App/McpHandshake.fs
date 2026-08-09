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

module internal McpHandshake =

    // The one MCP protocol revision this client supports and advertises in `initialize`. Accepting an older response
    // would also require using that negotiated version on later HTTP requests; pretending otherwise is not compatible.
    // Sent as the `MCP-Protocol-Version` header on HTTP requests too.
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

        // Known capability declarations are objects in this protocol revision. A scalar must not silently become
        // either an advertised or absent capability.
        for name in [ "tools"; "resources"; "prompts" ] do
            match capabilities.TryGetProperty name with
            | false, _ -> ()
            | true, value when value.ValueKind = JsonValueKind.Object -> ()
            | true, _ -> invalidOp (sprintf "mcp initialize capability '%s' must be an object" name)

        capabilities
