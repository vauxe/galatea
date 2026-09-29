namespace Galatea.Tui

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Net.Sockets
open System.Text
open System.Threading
open System.Threading.Tasks
open Galatea.Protocol

type Connection private (stream: Stream, output: StreamWriter) =
    let writeGate = new SemaphoreSlim(1, 1)
    let reader = LineReader(stream, 8 * 1024 * 1024)
    let initial = Queue<Notification>()
    let mutable reconnect: (CancellationToken -> Task<Connection>) option = None
    let mutable closed = 0

    member _.Reconnect cancellation =
        match reconnect with
        | Some connect -> connect cancellation
        | None -> Task.FromException<Connection>(InvalidOperationException "This connection cannot reconnect.")

    member private _.SetReconnect connect = reconnect <- Some connect

    member _.Read cancellation =
        task {
            if initial.Count > 0 then
                return Some(Ok(initial.Dequeue()))
            else
                let! line = reader.Read cancellation
                return line |> Option.map (Result.bind (ClientProtocol.decode (8 * 1024 * 1024)))
        }

    member _.Send(request, cancellation: CancellationToken) =
        task {
            let line = ClientProtocol.encode request

            if Encoding.UTF8.GetByteCount line > 1_048_576 then
                return
                    Error
                        { id = Some(Request.id request)
                          text = "Input line exceeds its byte limit." }
            else
                do! writeGate.WaitAsync cancellation

                try
                    do! output.WriteLineAsync(line.AsMemory(), cancellation)
                    do! output.FlushAsync cancellation
                    return Ok()
                finally
                    writeGate.Release() |> ignore
        }

    member _.Close() =
        if Interlocked.Exchange(&closed, 1) = 0 then
            // Abort the transport before disposing its writer: disposal must not flush
            // buffered requests after a failed send or wait for the peer to read them.
            stream.Dispose()

            try
                output.Dispose()
            with
            | :? IOException
            | :? ObjectDisposedException -> ()

        Task.CompletedTask

    // A connected socket can still belong to a host finishing idle shutdown.
    // Establish readiness with a read-only request before sending user work.
    member private this.Ready workdir cancellation =
        task {
            let id = Guid.NewGuid().ToString("N")
            let! sent = this.Send(Request.Initialize(id, workdir), cancellation)

            match sent with
            | Error problem -> raise (InvalidOperationException problem.text)
            | Ok() -> ()

            let mutable ready = false

            while not ready do
                let! line = reader.Read cancellation

                match line |> Option.map (Result.bind (ClientProtocol.decode (8 * 1024 * 1024))) with
                | Some(Ok(Notification.Query("ready", received, _))) when received = id -> ready <- true
                | Some(Ok(Notification.Problem problem)) when problem.id = Some id ->
                    raise (InvalidOperationException problem.text)
                | Some(Ok notification) -> initial.Enqueue notification
                | Some(Error detail) -> raise (InvalidDataException detail)
                | None -> raise (IOException "Backend closed during connection setup.")
        }

    static member Connect
        (socketPath: string, workdir: string, start: unit -> ProcessStartInfo, cancellation: CancellationToken)
        =
        task {
            use timeout = CancellationTokenSource.CreateLinkedTokenSource cancellation
            timeout.CancelAfter(TimeSpan.FromSeconds 15.)
            let mutable child: Process option = None
            let mutable diagnostics: Task<string> option = None
            let mutable connected = None
            let mutable failure = "Backend did not become ready."
            let mutable lostOwnerAt: DateTime option = None

            try
                try
                    while connected.IsNone do
                        timeout.Token.ThrowIfCancellationRequested()

                        let socket =
                            new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                        let mutable connection: Connection option = None

                        let closeCandidate () =
                            match connection with
                            | Some value -> value.Close() |> ignore
                            | None -> socket.Dispose()

                        try
                            do! socket.ConnectAsync(UnixDomainSocketEndPoint socketPath, timeout.Token)
                            let stream = new NetworkStream(socket, true)

                            let candidate =
                                new Connection(stream, new StreamWriter(stream, UTF8Encoding(false), 4096, true))

                            connection <- Some candidate
                            do! candidate.Ready workdir timeout.Token
                            candidate.SetReconnect(fun token -> Connection.Connect(socketPath, workdir, start, token))
                            connected <- Some candidate
                        with
                        | :? SocketException as error when
                            error.SocketErrorCode = SocketError.AddressNotAvailable
                            || error.SocketErrorCode = SocketError.ConnectionRefused
                            || error.SocketErrorCode = SocketError.ConnectionReset
                            ->
                            failure <- error.Message
                        | :? IOException as error -> failure <- error.Message
                        | error ->
                            closeCandidate ()
                            raise error

                        if connected.IsNone then
                            closeCandidate ()

                            let restart =
                                match child with
                                | None -> true
                                | Some value when value.HasExited && (value.ExitCode = 75 || value.ExitCode = 0) ->
                                    match lostOwnerAt with
                                    | None ->
                                        lostOwnerAt <- Some DateTime.UtcNow
                                        false
                                    | Some since -> DateTime.UtcNow - since >= TimeSpan.FromSeconds 1.
                                | Some value when value.HasExited && value.ExitCode <> 0 ->
                                    let detail =
                                        diagnostics
                                        |> Option.map (fun task -> task.GetAwaiter().GetResult())
                                        |> Option.defaultValue ""

                                    let detail =
                                        if String.IsNullOrWhiteSpace detail then
                                            let directory =
                                                Path.GetDirectoryName socketPath
                                                |> Option.ofObj
                                                |> Option.defaultValue "."

                                            "See " + Path.Combine(directory, "host.log") + "."
                                        else
                                            detail.Trim()

                                    raise (InvalidOperationException("Cannot start the backend: " + detail))
                                | _ -> false

                            if restart then
                                child |> Option.iter _.Dispose()
                                lostOwnerAt <- None
                                let info = start ()
                                info.UseShellExecute <- false
                                info.CreateNoWindow <- true
                                info.RedirectStandardInput <- true
                                info.RedirectStandardOutput <- true
                                info.RedirectStandardError <- true

                                let launched =
                                    Process.Start info
                                    |> Option.ofObj
                                    |> Option.defaultWith (fun () -> invalidOp "Cannot start the backend.")

                                child <- Some launched
                                launched.StandardInput.Close()
                                launched.StandardOutput.Close()

                                diagnostics <-
                                    Some(
                                        task {
                                            let buffer = Array.zeroCreate<char> 4096
                                            let mutable tail = ""
                                            let mutable reading = true

                                            while reading do
                                                let! count = launched.StandardError.ReadAsync(buffer.AsMemory())

                                                if count = 0 then
                                                    reading <- false
                                                else
                                                    tail <- tail + String(buffer, 0, count)

                                                    if tail.Length > 16384 then
                                                        tail <- tail.Substring(tail.Length - 16384)

                                            return tail
                                        }
                                    )

                            do! Task.Delay(50, timeout.Token)

                    return connected.Value
                with :? OperationCanceledException when not cancellation.IsCancellationRequested ->
                    return raise (TimeoutException("Cannot connect to the backend: " + failure))
            finally
                child |> Option.iter _.Dispose()
        }
