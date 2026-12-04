module Galatea.App.SocketClientConnectionTests

open System
open System.IO
open System.Net.Sockets
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.App.Transport
open Galatea.App.Fixtures
open Galatea.Protocol
open Galatea.TestSupport

let private hello =
    Notification.Host
        {
            instance = Guid.NewGuid().ToString("N")
            mode = HostMode.Shared
        }

let private withListener packet action =
    withDirectory "socket-client-" (fun directory ->
        task {
            use _claim = BackendDiscovery.claimSupervisor directory |> ok
            let path = BackendDiscovery.prepareSocket directory |> ok

            use listener =
                new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

            listener.Bind(UnixDomainSocketEndPoint path)
            File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
            listener.Listen 4
            use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
            let attaching = SocketClientConnection.Attach(directory, path, stop.Token)
            use! accepted = listener.AcceptAsync stop.Token
            use stream = new NetworkStream(accepted)
            do! stream.WriteAsync(Encoding.UTF8.GetBytes(packet: string).AsMemory(), stop.Token)
            return! action path listener stream attaching stop.Token
        })

let tests =
    testList
        "socket client connection/integration"
        [
            testCaseTask "an absent shared host is refused without creating application data" (fun () ->
                task {
                    let directory = TestPaths.temporaryPath "absent-host-"

                    let! outcome =
                        SocketClientConnection.AttachRunning(directory, CancellationToken.None)

                    Expect.isError outcome "attachment requires a host socket"
                    Expect.isFalse (Directory.Exists directory) "the client does not create application data"
                })
            testCaseTask "a stale socket cannot be attached" (fun () ->
                withDirectory "stale-client-" (fun directory ->
                    task {
                        use _claim = BackendDiscovery.claimSupervisor directory |> ok
                        let path = leaveStaleSocket directory
                        let! outcome = SocketClientConnection.Attach(directory, path, CancellationToken.None)
                        Expect.isError outcome "the socket must accept connections"
                        Expect.isTrue (File.Exists path) "only the host removes stale sockets"
                    }))
            testCaseTask "attach refuses an invalid first notification" (fun () ->
                task {
                    for packet in [ "{invalid}"; Protocol.encode (Notification.Quitting "not-a-greeting") ] do
                        do!
                            withListener (packet + "\n") (fun _ _ _ attaching _ ->
                                task {
                                    let! outcome = attaching
                                    Expect.isError outcome "attachment requires valid host metadata"
                                })
                })
            testCaseTask "reconnect verifies the socket and returns a live listener's greeting failure" (fun () ->
                withListener (Protocol.encode hello + "\n") (fun path (listener: Socket) _ attaching cancellation ->
                    task {
                        let! outcome = attaching
                        let connection = outcome |> ok

                        do!
                            withAsyncCleanup
                                (fun () ->
                                    task {
                                        let owner = UnixFileMode.UserRead ||| UnixFileMode.UserWrite
                                        File.SetUnixFileMode(path, owner ||| UnixFileMode.GroupRead)
                                        let! insecure = connection.Reconnect cancellation
                                        Expect.isError insecure "wrong socket permissions fail before connecting"
                                        Expect.isFalse (listener.Poll(0, SelectMode.SelectRead)) "no probe connected"

                                        File.SetUnixFileMode(path, owner)
                                        let reconnecting = connection.Reconnect cancellation
                                        use! accepted = listener.AcceptAsync cancellation
                                        use rejected = new NetworkStream(accepted)

                                        do!
                                            rejected.WriteAsync(
                                                Encoding.UTF8.GetBytes("{invalid}\n").AsMemory(),
                                                cancellation
                                            )

                                        let! failed = reconnecting

                                        Expect.equal
                                            failed
                                            (Error "The shared host did not send a valid host greeting.")
                                            "the first connection carries the greeting"

                                        Expect.isFalse
                                            (listener.Poll(0, SelectMode.SelectRead))
                                            "the live listener is not retried"
                                    })
                                (fun () -> task { do! connection.Close() })
                    }))
            testCaseTask "pre-greeting EOF retries discovery while the supervisor lock is still held" (fun () ->
                withDirectory "client-handoff-" (fun directory ->
                    task {
                        use _claim = BackendDiscovery.claimSupervisor directory |> ok
                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
                        let path = BackendDiscovery.prepareSocket directory |> ok

                        use oldListener =
                            new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                        oldListener.Bind(UnixDomainSocketEndPoint path)
                        File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                        oldListener.Listen 2
                        let connecting = SocketClientConnection.Connect(directory, stop.Token)
                        use! dropped = oldListener.AcceptAsync stop.Token

                        Expect.isFalse (dropped.Poll(0, SelectMode.SelectRead)) "no request precedes the greeting"
                        oldListener.Dispose()
                        dropped.Dispose()

                        use transport = SocketInput.create directory 2 ignore

                        let handling request _ =
                            Task.FromResult(Notification.Quitting(Request.id request))

                        let server =
                            transport.Run(
                                {
                                    request = handling
                                    failed = ignore
                                    stop = stop.Cancel
                                    snapshots =
                                        fun () ->
                                            [
                                                Notification.Host
                                                    {
                                                        instance = transport.Instance
                                                        mode = HostMode.Shared
                                                    }
                                            ]
                                },
                                stop.Token
                            )

                        do!
                            withAsyncCleanup
                                (fun () ->
                                    task {
                                        let! attached = connecting
                                        let connection = attached |> ok

                                        do!
                                            withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        let! greeting = connection.Read stop.Token

                                                        Expect.equal
                                                            greeting
                                                            (Some(
                                                                Ok(
                                                                    Notification.Host
                                                                        {
                                                                            instance = transport.Instance
                                                                            mode = HostMode.Shared
                                                                        }
                                                                )
                                                            ))
                                                            "attachment uses the replacement listener"
                                                    })
                                                (fun () -> task { do! connection.Close() })
                                    })
                                (fun () ->
                                    task {
                                        stop.Cancel()
                                        let! outcome = server
                                        outcome |> ok
                                    })
                    }))
            testCaseTask "the greeting, buffered notifications, and replies share one ordered stream" (fun () ->
                let snapshot = Notification.StartupNotice("fixture", 0, "buffered after greeting")

                withListener
                    ("\n" + Protocol.encode hello + "\n" + Protocol.encode snapshot + "\n")
                    (fun _ _ (stream: NetworkStream) attaching cancellation ->
                        task {
                            let! outcome = attaching
                            let connection = outcome |> ok

                            do!
                                withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! first = connection.Read cancellation
                                            Expect.equal first (Some(Ok hello)) "greeting arrives first"
                                            let! next = connection.Read cancellation
                                            Expect.equal next (Some(Ok snapshot)) "buffered notification is retained"

                                            use reader = new StreamReader(stream, leaveOpen = true)
                                            let request = Request.QuitAgent "shutdown"
                                            let! sent = connection.Send(request, cancellation)
                                            Expect.isOk sent "send completes after writing the request"
                                            let! raw = reader.ReadLineAsync cancellation

                                            Expect.equal
                                                raw
                                                (ClientProtocol.encode request)
                                                "one request is written as one line"

                                            let reply = Notification.Quitting "shutdown"

                                            do!
                                                stream.WriteAsync(
                                                    Encoding.UTF8.GetBytes(Protocol.encode reply + "\n").AsMemory(),
                                                    cancellation
                                                )

                                            stream.Socket.Shutdown(SocketShutdown.Send)

                                            let! response = connection.Read cancellation
                                            Expect.equal response (Some(Ok reply)) "reply is delivered before EOF"
                                            let! eof = connection.Read cancellation
                                            Expect.isNone eof "connection completes after the reply"
                                        })
                                    (fun () -> task { do! connection.Close() })
                        }))
            testCaseTask "attach checks the socket mode before opening a connection" (fun () ->
                withDirectory "private-client-" (fun directory ->
                    task {
                        use _claim = BackendDiscovery.claimSupervisor directory |> ok
                        let path = BackendDiscovery.prepareSocket directory |> ok

                        use listener =
                            new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                        listener.Bind(UnixDomainSocketEndPoint path)

                        File.SetUnixFileMode(
                            path,
                            UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.GroupRead
                        )

                        listener.Listen 1
                        let! outcome = SocketClientConnection.Attach(directory, path, CancellationToken.None)
                        Expect.isError outcome "shared socket mode is refused before connecting"
                        Expect.isFalse (listener.Poll(0, SelectMode.SelectRead)) "nothing connected"
                    }))
        ]
