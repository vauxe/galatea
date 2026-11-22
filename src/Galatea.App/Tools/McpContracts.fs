namespace Galatea.App.Tools

open System
open System.Text.Json
open System.Threading
open System.Threading.Tasks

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

/// Defers disposal of shared synchronization resources until admitted operations have finished.
type internal McpLifetime(name: string, release: unit -> unit) =
    let gate = obj ()
    let mutable closed = 0
    let mutable active = 0
    let mutable stopped = false

    member _.IsClosed = Volatile.Read(&closed) <> 0

    member this.Enter() =
        lock gate (fun () ->
            ObjectDisposedException.ThrowIf(this.IsClosed, name)
            active <- active + 1)

        { new IDisposable with
            member _.Dispose() =
                lock gate (fun () ->
                    active <- active - 1

                    if active = 0 && stopped then
                        release ()) }

    member _.Close(stop: unit -> unit) =
        if Interlocked.Exchange(&closed, 1) = 0 then
            try
                stop ()
            finally
                lock gate (fun () ->
                    stopped <- true

                    if active = 0 then
                        release ())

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
