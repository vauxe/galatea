namespace Galatea.App.Tools

open System
open Galatea.App.Common

[<RequireQualifiedAccess>]
type McpMountTransport =
    | Stdio of maximumMessageBytes: int * command: string * arguments: string list * environment: Set<string>
    | Http of maximumResponseBytes: int * url: string * auth: CredentialSource option

type McpMountOptions =
    {
        prefix: string
        required: bool
        discoveryTimeout: TimeSpan
        callTimeout: TimeSpan
        transport: McpMountTransport
    }
