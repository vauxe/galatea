namespace Galatea.App

open System

[<RequireQualifiedAccess>]
type McpMountTransport =
    | Stdio of maximumMessageBytes: int * command: string * arguments: string list
    | Http of maximumResponseBytes: int * url: string

type McpMountOptions =
    { prefix: string
      discoveryTimeout: TimeSpan
      callTimeout: TimeSpan
      authority: string
      credential: string
      transport: McpMountTransport }
