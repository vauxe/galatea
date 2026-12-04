namespace Galatea.App.Tools

open System

[<RequireQualifiedAccess>]
type McpMountTransport =
    | Stdio of maximumMessageBytes: int * command: string * arguments: string list * environment: Set<string>
    | Http of maximumResponseBytes: int * url: string

[<RequireQualifiedAccess>]
type McpAuth =
    | Environment of name: string
    | File of path: string

type McpMountOptions =
    {
        prefix: string
        required: bool
        auth: McpAuth option
        discoveryTimeout: TimeSpan
        callTimeout: TimeSpan
        transport: McpMountTransport
    }
