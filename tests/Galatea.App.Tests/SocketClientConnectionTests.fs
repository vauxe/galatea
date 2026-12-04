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
open Galatea.Tui
open Galatea.TestSupport

let private hello =
    ServerFrame.Event(
        HostEvent.Host
            {
                instance = Guid.NewGuid().ToString("N")
                mode = HostMode.Shared
            }
    )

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
            testCaseTask "v1 rejection preserves its reason at attachment" (fun () ->
                withListener
                    ("""{"kind":"problem","problem":{"code":"refused","text":"client limit reached"}}"""
                     + "\n")
                    (fun _ _ _ attaching _ ->
                        task {
                            match! attaching with
                            | Error reason ->
                                Expect.stringContains reason "v1" "incompatible host"
                                Expect.stringContains reason "client limit reached" "v1 refusal reason"
                            | Ok _ -> failtest "v1 host accepted"
                        }))

            testCaseTask "a malformed admission reply preserves the original wire request for retry" (fun () ->
                withListener (Protocol.encode hello + "\n") (fun _ _ (stream: NetworkStream) attaching token ->
                    task {
                        let! attached = attaching
                        let connection = ok attached

                        let verify () =
                            task {
                                let! _ = connection.Read token
                                let initial = ClientState.create "/project" "draft"

                                let submitted, _ =
                                    ClientDrafts.beginMessage "draft" "m" "hello" MessageOrigin.Composer initial

                                let original = submitted.pending["m"].request
                                use reader = new StreamReader(stream, leaveOpen = true)
                                let! sent = connection.Send(original, token)
                                Expect.isOk sent "first write"
                                let! first = reader.ReadLineAsync token

                                let broken =
                                    """{"v":2,"type":"reply","id":"m","result":{"op":"session.message","session":"s","input":"","sequence":1}}"""

                                do! stream.WriteAsync(Encoding.UTF8.GetBytes(broken + "\n").AsMemory(), token)
                                let! packet = connection.Read token

                                match packet with
                                | Some(Error(ClientReadError.InvalidReply(id, reason))) ->
                                    let unknown, _ =
                                        ClientTransition.update 0L (ClientEvent.InvalidReply(id, reason)) submitted

                                    let retrying, effects =
                                        ClientTransition.update
                                            0L
                                            (ClientEvent.Act(ClientAction.RetryPending id))
                                            unknown

                                    let retry =
                                        effects
                                        |> List.pick (function
                                            | ClientEffect.Send r -> Some r
                                            | _ -> None)

                                    let! resent = connection.Send(retry, token)
                                    Expect.isOk resent "same connection stays usable"
                                    let! second = reader.ReadLineAsync token
                                    Expect.equal second first "same ID and payload"

                                    let refused =
                                        ServerFrame.Problem
                                            {
                                                owner = ProblemOwner.Request id
                                                code = ProblemCode.Refused
                                                text = "closed"
                                            }

                                    do!
                                        stream.WriteAsync(
                                            Encoding.UTF8.GetBytes(Protocol.encode refused + "\n").AsMemory(),
                                            token
                                        )

                                    let! rejection = connection.Read token

                                    Expect.equal
                                        rejection
                                        (Some(Ok refused))
                                        "explicit host refusal has wire provenance"

                                    let settled, _ =
                                        ClientTransition.update 0L (ClientEvent.Received refused) retrying

                                    Expect.isFalse
                                        (settled.pending.ContainsKey id)
                                        "explicit refusal retires the write"
                                | other -> failtestf "expected local decode failure, got %O" other
                            }

                        do! withAsyncCleanup verify (fun () -> task { do! connection.Close() })
                    }))

            testCaseTask "a connected listener that repeatedly closes before hello is diagnosed" (fun () ->
                withDirectory "client-eof-" (fun directory ->
                    task {
                        use _claim = BackendDiscovery.claimSupervisor directory |> ok
                        let path = BackendDiscovery.prepareSocket directory |> ok

                        use listener =
                            new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                        listener.Bind(UnixDomainSocketEndPoint path)
                        File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                        listener.Listen 4
                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                        let closing =
                            task {
                                let mutable attempts = 0

                                try
                                    while not stop.IsCancellationRequested do
                                        use! _peer = listener.AcceptAsync stop.Token
                                        attempts <- attempts + 1
                                with :? OperationCanceledException when stop.IsCancellationRequested ->
                                    ()

                                return attempts
                            }

                        let! outcome = SocketClientConnection.AttachRunning(directory, stop.Token)
                        stop.Cancel()
                        let! attempts = closing
                        Expect.isGreaterThan attempts 1 "greeting retried"

                        match outcome with
                        | Error reason ->
                            Expect.stringContains reason "closed before its greeting" "connected EOF diagnosis"
                        | Ok _ -> failtest "empty greeting"
                    }))

            testCaseTask "an EOF followed by a vanished listener returns discovery to the supervisor" (fun () ->
                withDirectory "client-eof-handoff-" (fun directory ->
                    task {
                        let path = BackendDiscovery.prepareSocket directory |> ok

                        use listener =
                            new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                        listener.Bind(UnixDomainSocketEndPoint path)
                        File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                        listener.Listen 1
                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                        let connecting = SocketClientConnection.Connect(directory, stop.Token)
                        use! peer = listener.AcceptAsync stop.Token
                        listener.Dispose()
                        peer.Dispose()
                        let! outcome = connecting
                        let connection = ok outcome

                        let verify () =
                            task {
                                let! greeting = connection.Read stop.Token

                                match greeting with
                                | Some(Ok(ServerFrame.Event(HostEvent.Host _))) -> ()
                                | other -> failtestf "unexpected replacement greeting %O" other

                                let! quit = CliRequest.send connection stop.Token (Request.QuitAgent "done")
                                Expect.isOk quit "replacement host shuts down"
                            }

                        do! withAsyncCleanup verify (fun () -> task { do! connection.Close() })

                        do!
                            eventually 5. "replacement host released lock" (fun () ->
                                match BackendDiscovery.claimSupervisor directory with
                                | Ok claim ->
                                    claim.Dispose()
                                    true
                                | Error _ -> false)
                    }))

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
                    for packet in
                        [
                            "{invalid}"
                            Protocol.encode (ServerFrame.Reply(HostReply.Quitting "not-a-greeting"))
                        ] do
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

                                        match failed with
                                        | Error reason ->
                                            Expect.stringContains
                                                reason
                                                "invalid start of a property name"
                                                "diagnoses malformed JSON on the same connection"
                                        | Ok _ -> failtest "Malformed greeting was accepted"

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
                            Task.FromResult(ServerFrame.Reply(HostReply.Quitting(Request.id request)))

                        let server =
                            transport.Run(
                                {
                                    sessionDetail = fun _ -> None
                                    request = handling
                                    failed = ignore
                                    stop = stop.Cancel
                                    snapshots =
                                        fun () ->
                                            [
                                                ServerFrame.Event(
                                                    HostEvent.Host
                                                        {
                                                            instance = transport.Instance
                                                            mode = HostMode.Shared
                                                        }
                                                )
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
                                                                    ServerFrame.Event(
                                                                        HostEvent.Host
                                                                            {
                                                                                instance = transport.Instance
                                                                                mode = HostMode.Shared
                                                                            }
                                                                    )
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
                let snapshot =
                    ServerFrame.Event(HostEvent.StartupNotice("fixture", 0, "buffered after greeting"))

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

                                            let reply = ServerFrame.Reply(HostReply.Quitting "shutdown")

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
