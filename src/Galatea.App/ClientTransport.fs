namespace Galatea.App

open System
open System.IO
open System.Net.Sockets
open System.Text
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open System.Collections.Concurrent
open Galatea.Protocol
open Galatea.Core

type internal ClientConnection =
    { source: InputSource
      isOperator: bool
      input: Stream
      send: Notification -> unit
      cancellation: CancellationToken }

type internal ClientTransport =
    inherit IDisposable
    abstract Publish: InputSource option * Notification -> unit
    abstract Run: (ClientConnection -> Task<unit>) * CancellationToken -> Task<unit>
    abstract Complete: unit -> Task<unit>

// Only this writer touches the connection's output. Producers never wait for
// a terminal or socket; a full queue closes that connection.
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
            | :? ObjectDisposedException
            | :? TimeoutException -> disconnect ()
        }

    member _.Cancellation = stop.Token

    member _.Send(notification) =
        let text = Protocol.encode notification
        let bytes = int64 (Encoding.UTF8.GetByteCount text) + 1L

        lock gate (fun () ->
            if not ended then
                if bytes > maximumBytes - queued then
                    disconnect ()
                else
                    queued <- queued + bytes
                    queue.Writer.TryWrite(text, bytes) |> ignore)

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
        let writer =
            new ClientOutput(output, outputBytes, (fun () -> input.Close()), cancellation)

        { new ClientTransport with
            member _.Publish(_, notification) = writer.Send notification

            member _.Run(handleClient, _) =
                handleClient
                    { source = operatorSource
                      isOperator = true
                      input = input
                      send = writer.Send
                      cancellation = writer.Cancellation }

            member _.Complete() = writer.Complete()
            member _.Dispose() = (writer :> IDisposable).Dispose() }

    let socket directory maximumClients =
        let clients = ConcurrentDictionary<Guid, ClientOutput>()
        let active = ConcurrentDictionary<Guid, Task>()
        let shutdown = new CancellationTokenSource()
        let mutable listener: Socket option = None
        let mutable ownsPath = false
        let path = Path.Combine(directory, "clients.socket")

        let handleSocket (handleClient: ClientConnection -> Task<unit>) (socket: Socket) token id =
            task {
                use socket = socket
                use stream = new NetworkStream(socket, false)
                use output = new StreamWriter(stream, UTF8Encoding(false), 4096, true)

                use writer =
                    new ClientOutput(output, outputBytes, (fun () -> socket.Dispose()), token)

                clients[id] <- writer

                let! failure =
                    task {
                        try
                            do!
                                handleClient
                                    { source = operatorSource
                                      isOperator = true
                                      input = stream
                                      send = writer.Send
                                      cancellation = writer.Cancellation }

                            return None
                        with
                        | :? IOException
                        | :? SocketException
                        | :? ObjectDisposedException
                        | :? OperationCanceledException -> return None
                        | failure -> return Some failure
                    }

                clients.TryRemove id |> ignore
                writer.Disconnect()
                do! writer.Complete()
                failure |> Option.iter raise
            }

        let complete () =
            task {
                shutdown.Cancel()
                listener |> Option.iter _.Dispose()

                for writer in clients.Values do
                    writer.Disconnect()

                let tasks = active.Values |> Seq.toArray

                if tasks.Length > 0 then
                    do! Task.WhenAll tasks

                if ownsPath then
                    File.Delete path
                    ownsPath <- false
            }

        { new ClientTransport with
            member _.Publish(_, notification) =
                for writer in clients.Values do
                    writer.Send notification

            member _.Run(handleClient, cancellation) =
                task {
                    if not Socket.OSSupportsUnixDomainSockets then
                        invalidOp "This platform does not support Unix domain sockets."

                    use linked =
                        CancellationTokenSource.CreateLinkedTokenSource(cancellation, shutdown.Token)

                    use server =
                        new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                    listener <- Some server
                    // The store owner starts this listener. An old socket can only
                    // belong to an earlier owner; never remove another kind of file.
                    if File.Exists path then
                        use probe =
                            new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                        try
                            do! probe.ConnectAsync(UnixDomainSocketEndPoint path, linked.Token)
                            invalidOp "A client socket is already accepting connections."
                        with :? SocketException as error when error.SocketErrorCode = SocketError.ConnectionRefused ->
                            if (File.GetAttributes path).HasFlag FileAttributes.ReparsePoint then
                                invalidOp "The client socket path is a link."

                            if OperatingSystem.IsWindows() then
                                invalidOp "Remove the stale client socket before starting serve."

                            let test =
                                if File.Exists "/usr/bin/test" then
                                    "/usr/bin/test"
                                else
                                    "/bin/test"

                            let start = Diagnostics.ProcessStartInfo(test, UseShellExecute = false)
                            start.ArgumentList.Add "-S"
                            start.ArgumentList.Add path

                            use check =
                                Diagnostics.Process.Start start
                                |> Option.ofObj
                                |> Option.defaultWith (fun () -> invalidOp "Cannot inspect stale socket.")

                            do! check.WaitForExitAsync(linked.Token)

                            if check.ExitCode <> 0 then
                                invalidOp "The client socket path is not a stale socket."

                            File.Delete path

                    server.Bind(UnixDomainSocketEndPoint path)
                    ownsPath <- true

                    if not (OperatingSystem.IsWindows()) then
                        File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)

                    server.Listen maximumClients

                    let! failure =
                        task {
                            try
                                while not linked.IsCancellationRequested do
                                    let! socket = server.AcceptAsync(linked.Token)

                                    if clients.Count >= maximumClients then
                                        socket.Dispose()
                                    else
                                        let id = Guid.NewGuid()

                                        let work = handleSocket handleClient socket linked.Token id

                                        active[id] <- work

                                        for pair in active.ToArray() do
                                            if pair.Value.IsCompleted then
                                                active.TryRemove pair.Key |> ignore
                                                do! pair.Value

                                return None
                            with
                            | :? OperationCanceledException -> return None
                            | failure -> return Some failure
                        }

                    do! complete ()
                    failure |> Option.iter raise
                }

            member _.Complete() = complete ()

            member _.Dispose() =
                shutdown.Cancel()
                listener |> Option.iter _.Dispose()

                for writer in clients.Values do
                    writer.Disconnect()

                if ownsPath then
                    File.Delete path

                shutdown.Dispose() }
