namespace Galatea.App

open Galatea.Runtime

open System
open System.IO
open System.Text
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Protocol
open Galatea.Core

type internal ClientHandlers =
    { request: Request -> CancellationToken -> Task<Notification>
      failed: exn -> unit
      waitForCompletion: string list -> CancellationToken -> Task<Result<unit, string>>
      snapshots: unit -> Notification list }

module internal ClientHandlers =
    let respond handle request cancellation =
        task {
            let! result = handle request cancellation

            return
                match result with
                | Ok notification -> notification
                | Error detail ->
                    Notification.Problem
                        { id = Some(Request.id request)
                          session = None
                          text = detail }
        }

type internal ClientTransport =
    inherit IDisposable
    abstract Instance: string
    abstract Mode: HostMode
    abstract PublicationGate: obj
    abstract Publish: Notification -> unit
    /// The client outcome, or Ok when a shared host stops serving.
    abstract Run: ClientHandlers * CancellationToken -> Task<Result<unit, string>>
    abstract Complete: unit -> Task<unit>

module internal NotificationLine =
    /// Encodes a notification once for every receiver. An object over the client
    /// line limit becomes a problem that keeps its request correlation.
    let encode notification =
        let text = Protocol.encode notification

        if Encoding.UTF8.GetByteCount text <= ClientLimits.maxObjectUtf8Bytes then
            text
        else
            let id =
                match notification with
                | Notification.Workspace(id, _)
                | Notification.Settings(id, _)
                | Notification.History(id, _)
                | Notification.Sessions(id, _)
                | Notification.Capabilities(id, _)
                | Notification.Renamed(id, _)
                | Notification.Accepted(id, _, _, _) -> Some id
                | _ -> None

            Protocol.encode (
                Notification.Problem
                    { id = id
                      session = None
                      text = "Notification exceeds the client line limit; narrow or page the query." }
            )

// Only this writer touches the connection's output. Producers never wait for
// a client; a full queue closes that connection.
type internal ClientOutput
    (output: TextWriter, maximumBytes: int64, close: unit -> unit, cancellation: CancellationToken) =
    let queue =
        Channel.CreateUnbounded<string * int64>(UnboundedChannelOptions(SingleReader = true))

    let gate = obj ()
    let stop = CancellationTokenSource.CreateLinkedTokenSource cancellation
    let mutable queued = 0L
    let mutable ended = false
    let mutable closed = false

    let disconnect () =
        lock gate (fun () ->
            if not closed then
                closed <- true
                ended <- true
                queue.Writer.TryComplete() |> ignore
                stop.Cancel()
                close ())

    let enqueue (text: string) =
        let bytes = int64 (Encoding.UTF8.GetByteCount text) + 1L

        lock gate (fun () ->
            if not ended then
                if bytes > maximumBytes - queued then
                    disconnect ()
                else
                    queued <- queued + bytes
                    queue.Writer.TryWrite(text, bytes) |> ignore)

    let pump =
        task {
            try
                let mutable reading = true

                while reading do
                    let! available = queue.Reader.WaitToReadAsync(stop.Token)

                    if not available then
                        reading <- false
                    else
                        let mutable item = Unchecked.defaultof<string * int64>

                        while queue.Reader.TryRead(&item) do
                            let text, bytes = item

                            do!
                                output
                                    .WriteLineAsync(text.AsMemory(), stop.Token)
                                    .WaitAsync(TimeSpan.FromSeconds 10., stop.Token)

                            do! output.FlushAsync(stop.Token).WaitAsync(TimeSpan.FromSeconds 10., stop.Token)
                            lock gate (fun () -> queued <- queued - bytes)
            with
            | :? OperationCanceledException -> ()
            | :? IOException
            | :? System.Net.HttpListenerException
            | :? ObjectDisposedException
            | :? TimeoutException -> disconnect ()
        }

    member _.Cancellation = stop.Token

    /// Queues one line from `NotificationLine.encode`.
    member _.Send(line: string) = enqueue line

    member _.Heartbeat() = enqueue ""

    member _.Disconnect() = disconnect ()

    member _.Complete() =
        task {
            lock gate (fun () ->
                ended <- true
                queue.Writer.TryComplete() |> ignore)

            try
                do! pump.WaitAsync(TimeSpan.FromSeconds 10.)
            with :? TimeoutException ->
                disconnect ()
        }

    interface IDisposable with
        member _.Dispose() =
            disconnect ()
            stop.Dispose()

module internal ClientTransports =
    let outputBytes = 8L * 1024L * 1024L
