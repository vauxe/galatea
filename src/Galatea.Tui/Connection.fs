namespace Galatea.Tui

open System
open System.Diagnostics
open System.IO
open System.Net.Sockets
open System.Text
open System.Threading
open System.Threading.Tasks
open Galatea.Protocol

type Connection private (input: Stream, output: StreamWriter, close: unit -> Task) =
    let writeGate = new SemaphoreSlim(1, 1)
    let reader = LineReader(input, 8 * 1024 * 1024)

    member _.Read cancellation =
        task {
            let! line = reader.Read cancellation
            return line |> Option.map (Result.bind (ClientProtocol.decode (8 * 1024 * 1024)))
        }

    member _.Send(request, cancellation: CancellationToken) =
        task {
            do! writeGate.WaitAsync cancellation

            try
                do! output.WriteLineAsync((ClientProtocol.encode request).AsMemory(), cancellation)
                do! output.FlushAsync cancellation
            finally
                writeGate.Release() |> ignore
        }

    member _.Close() = close ()

    static member Connect(socketPath: string, start: unit -> ProcessStartInfo, cancellation: CancellationToken) =
        task {
            let socket =
                new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

            try
                do! socket.ConnectAsync(UnixDomainSocketEndPoint socketPath, cancellation)
                let stream = new NetworkStream(socket, true)
                let writer = new StreamWriter(stream, UTF8Encoding(false), 4096, true)

                return
                    new Connection(
                        stream,
                        writer,
                        fun () ->
                            task {
                                writer.Dispose()
                                stream.Dispose()
                            }
                    )
            with
            | :? SocketException as error when
                error.SocketErrorCode = SocketError.AddressNotAvailable
                || error.SocketErrorCode = SocketError.ConnectionRefused
                ->
                socket.Dispose()
                let info = start ()
                info.UseShellExecute <- false
                info.RedirectStandardInput <- true
                info.RedirectStandardOutput <- true
                info.RedirectStandardError <- true

                let child =
                    Process.Start info
                    |> Option.ofObj
                    |> Option.defaultWith (fun () -> invalidOp "Cannot start the agent.")
                // Drain diagnostics independently so a full stderr pipe cannot stop the agent.
                let diagnostics =
                    task {
                        let buffer = Array.zeroCreate<char> 4096
                        let mutable tail = ""
                        let mutable ended = false

                        while not ended do
                            let! count = child.StandardError.ReadAsync(buffer.AsMemory(), cancellation)

                            if count = 0 then
                                ended <- true
                            else
                                tail <- tail + String(buffer, 0, count)

                                if tail.Length > 16384 then
                                    tail <- tail[tail.Length - 16384 ..]

                        return tail
                    }

                return
                    new Connection(
                        child.StandardOutput.BaseStream,
                        child.StandardInput,
                        fun () ->
                            task {
                                child.StandardInput.Close()
                                // EOF lets open finish its durable work. Drain output until it exits.
                                do! child.StandardOutput.BaseStream.CopyToAsync(Stream.Null)
                                do! child.WaitForExitAsync()
                                let! detail = diagnostics
                                let code = child.ExitCode
                                child.Dispose()

                                if code <> 0 then
                                    invalidOp ("Agent exited: " + detail)
                            }
                    )
            | error ->
                socket.Dispose()
                return raise error
        }
