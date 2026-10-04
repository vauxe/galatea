namespace Galatea.App

open System
open System.IO
open System.Text
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Protocol
open Galatea.Core

type internal ClientConnection =
    { input: Stream
      send: Notification -> unit
      cancellation: CancellationToken
      subscribe: (unit -> unit) -> unit }

type internal ClientTransport =
    inherit IDisposable
    abstract Instance: string
    abstract PublicationGate: obj
    abstract Publish: Notification -> unit
    abstract Run: (ClientConnection -> Task<unit>) * (unit -> bool) option * CancellationToken -> Task<unit>
    abstract Complete: unit -> Task<unit>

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

    member _.Send(notification) =
        let text = Protocol.encode notification

        let text =
            if Encoding.UTF8.GetByteCount text > 1_048_576 then
                let id =
                    match notification with
                    | Notification.Query(_, id, _) -> Some id
                    | Notification.Accepted(id, _, _, _) -> Some id
                    | _ -> None

                Protocol.encode (
                    Notification.Problem
                        { id = id
                          text = "Notification exceeds the client line limit; narrow or page the query." }
                )
            else
                text

        enqueue text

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
    let operatorSource =
        { principal = "operator"
          channel = "local"
          origin = InputOrigin.Principal }

    let outputBytes = 8L * 1024L * 1024L

    let stdio (input: Stream) (output: TextWriter) cancellation =
        let gate = obj ()
        let instance = Guid.NewGuid().ToString("N")

        let writer =
            new ClientOutput(output, outputBytes, (fun () -> input.Close()), cancellation)

        { new ClientTransport with
            member _.Instance = instance
            member _.PublicationGate = gate

            member _.Publish notification =
                lock gate (fun () -> writer.Send notification)

            member _.Run(handleClient, _, cancellation) =
                task {
                    use reading =
                        CancellationTokenSource.CreateLinkedTokenSource(cancellation, writer.Cancellation)
                    // stdin implementations need not honor ReadAsync cancellation.
                    // Stop only the input here; Complete still drains final output.
                    use _closeInput = reading.Token.Register(fun () -> input.Close())

                    try
                        do!
                            handleClient
                                { input = input
                                  send = writer.Send
                                  cancellation = reading.Token
                                  subscribe = fun initial -> lock gate initial }
                    with
                    | :? OperationCanceledException
                    | :? ObjectDisposedException
                    | :? IOException when cancellation.IsCancellationRequested ->
                        cancellation.ThrowIfCancellationRequested()
                }

            member _.Complete() = writer.Complete()
            member _.Dispose() = (writer :> IDisposable).Dispose() }
