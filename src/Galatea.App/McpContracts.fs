namespace Galatea.App

open System
open System.Text.Json
open System.Threading
open System.Threading.Tasks

type McpTransport =
    { send: string -> Task<unit>
      receive: unit -> Task<string option>
      dispose: unit -> unit }

// A call ends at its deadline or caller cancellation without closing the connection.
// `isClosed` reports a dead transport, which the mount replaces on the next call.
type McpClient =
    { call: string -> obj -> CancellationToken -> Task<JsonElement>
      notify: string -> obj -> Task<unit>
      isClosed: unit -> bool
      dispose: unit -> unit }

type internal McpSessionExpiredException(message: string) =
    inherit Exception(message)

[<RequireQualifiedAccess>]
type McpMountTransport =
    | Stdio of maximumMessageBytes: int * command: string * arguments: string list
    | Http of maximumResponseBytes: int * url: string

[<RequireQualifiedAccess>]
type McpAuth =
    | Environment of name: string
    | File of path: string

type McpMountOptions =
    { prefix: string
      required: bool
      writes: bool
      auth: McpAuth option
      discoveryTimeout: TimeSpan
      callTimeout: TimeSpan
      transport: McpMountTransport }
