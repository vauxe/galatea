namespace Galatea.App.Tools

open System

[<RequireQualifiedAccess>]
type McpAuth =
    | Environment of name: string
    | File of path: string

[<RequireQualifiedAccess>]
type McpMountTransport =
    | Stdio of maximumMessageBytes: int * command: string * arguments: string list * environment: Set<string>
    | Http of maximumResponseBytes: int * url: string * auth: McpAuth option

type McpMountOptions =
    {
        prefix: string
        required: bool
        discoveryTimeout: TimeSpan
        callTimeout: TimeSpan
        transport: McpMountTransport
    }
