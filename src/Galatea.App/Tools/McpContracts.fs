namespace Galatea.App.Tools

open System
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.App.Common

/// An owned MCP transport. Disposal is idempotent and stops its physical connection.
type McpTransport =
    { send: string -> Task<unit>
      receive: unit -> Task<string option>
      dispose: unit -> unit }

    interface IDisposable with
        member this.Dispose() = this.dispose ()

// A call ends at its deadline or caller cancellation without closing the connection.
// `isClosed` reports a dead transport, which the mount replaces on the next call.
type McpClient =
    { call: string -> obj -> CancellationToken -> Task<JsonElement>
      notify: string -> obj -> Task<unit>
      isClosed: unit -> bool
      dispose: unit -> unit }

    interface IDisposable with
        member this.Dispose() = this.dispose ()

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
      auth: McpAuth option
      discoveryTimeout: TimeSpan
      callTimeout: TimeSpan
      transport: McpMountTransport }

module McpMountOptions =
    let private transportFields transport =
        match transport with
        | McpMountTransport.Stdio(maximum, command, arguments) ->
            [ "stdio"; string<int> maximum; command; string<int> arguments.Length ]
            @ arguments
        | McpMountTransport.Http(maximum, url) -> [ "http"; string<int> maximum; url ]

    let private authFields auth =
        match auth with
        | None -> [ "none" ]
        | Some(McpAuth.Environment name) -> [ "environment"; name ]
        | Some(McpAuth.File path) -> [ "file"; path ]

    /// Stable text of every option that can change a mount's authority, for task-authorization identity.
    let identityText (options: McpMountOptions) =
        [ options.prefix
          (if options.required then "required" else "optional")
          string<int64> options.discoveryTimeout.Ticks
          string<int64> options.callTimeout.Ticks ]
        @ authFields options.auth
        @ transportFields options.transport
        |> Canonical.encodeFields
