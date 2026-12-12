module Galatea.App.SocketInputTests

open Galatea.Core
open System
open System.IO
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Microsoft.Data.Sqlite
open Expecto
open Galatea.Protocol
open Galatea.Agent
open Galatea.Tui
open Galatea.App.Backend
open Galatea.App.Common
open Galatea.App.Tools
open Galatea.App.Transport
open Galatea.App.Fixtures
open Galatea.TestSupport

let private ready directory (server: Task<Result<unit, string>>) =
    task {
        do! eventually 5. "shared host starts listening" (fun () -> hasSharedHost directory || server.IsCompleted)

        if server.IsCompleted then
            let! outcome = server
            outcome |> ok

        return sharedSocketPath directory
    }

let private waitForListening (listening: Task) (server: Task<Result<unit, string>>) (cancellation: CancellationToken) =
    task {
        let! first = Task.WhenAny(listening, server).WaitAsync cancellation

        if first = server then
            let! outcome = server
            outcome |> ok

        do! listening.WaitAsync cancellation
    }

let private withBackend maximum action =
    withDirectory "socket-host-" (fun root ->
        task {
            let directory = Path.Combine(root, "data")
            use stop = new CancellationTokenSource()

            let server =
                AgentBackend.startWithClock
                    TimeProvider.System
                    maximum
                    Fixtures.services
                    directory
                    None
                    ignore
                    ignore
                    stop.Token

            return!
                withAsyncCleanup
                    (fun () ->
                        task {
                            let! path = ready directory server
                            return! action root directory path server stop
                        })
                    (fun () ->
                        task {
                            stop.Cancel()
                            let! outcome = server.WaitAsync(TimeSpan.FromSeconds 10.)
                            return outcome |> ok
                        })
        })

let private send (stream: Stream) (raw: string) cancellation =
    stream.WriteAsync(Encoding.UTF8.GetBytes(raw + "\n").AsMemory(), cancellation).AsTask()

let private receive (reader: BoundedLineReader) cancellation =
    task {
        let! line = reader.Read cancellation
        return line |> Option.defaultWith (fun () -> failtest "socket closed") |> ok
    }

let private post stream reader id raw =
    task {
        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
        do! send stream raw stop.Token
        let mutable reply = None

        while reply.IsNone do
            let! line = receive reader stop.Token
            let item = parseJson line

            if TestJson.notificationId item = Some id then
                reply <- Some item

        return reply.Value
    }

let private kind (item: JsonElement) = TestJson.operation item

let private greeting instance =
    ServerFrame.Event(
        HostEvent.Host
            {
                storeId = "fixture"
                instance = instance

            }
    )

let private handlers instance request =
    {
        request = request
        failed = ignore
        stop = ignore
        sessionSnapshot = fun _ target -> target, None
        groupSnapshot = fun _ -> Ok None
        snapshots = fun () -> [ greeting instance ]
    }

let private subscriptionHandoff () =
    withDirectory "Group-handoff-" (fun directory ->
        task {
            use stop = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

            let snapshot group : GroupSnapshot =
                {
                    group_id = group

                    title = group
                    archived = false
                    updated_at = 0L
                    latest_seq = 0L
                    members = []
                }

            let posted group =
                let message: GroupMessage =
                    {
                        group_id = group
                        seq = 1L
                        id = "post"
                        sender = GroupSender.User
                        content = "during handoff"
                    }

                ServerFrame.Event(HostEvent.GroupMessage message)

            use transport = SocketInput.create directory 1 ignore stop.Token

            let updates = ResizeArray<Task>()

            let groupSnapshot =
                function
                | Some group when group <> "missing" ->
                    let captured = snapshot group
                    use attempting = new ManualResetEventSlim()

                    updates.Add(
                        Task.Run(fun () ->
                            attempting.Set()
                            transport.Publish(posted group)

                            transport.Publish(
                                ServerFrame.Event(
                                    HostEvent.GroupUpdated
                                        { captured with
                                            title = "updated"
                                            latest_seq = 1L
                                        }
                                )
                            )

                            transport.Publish(ServerFrame.Event(HostEvent.GroupDeleted group)))
                    )

                    attempting.Wait(stop.Token)
                    Ok(Some captured)
                | None -> Ok None
                | Some _ -> Error "missing Group"

            let running =
                transport.Run(
                    { handlers transport.Instance (fun _ _ -> failtest "unexpected request") with
                        groupSnapshot = groupSnapshot
                    }
                )

            try
                let! _ = ready directory running
                let! attached = SocketClientConnection.AttachRunning(directory, stop.Token)
                let client = attached |> ok

                let read () =
                    task {
                        let! item = client.Read stop.Token
                        return item |> Option.defaultWith (fun () -> failtest "connection ended") |> ok
                    }

                let reply id =
                    task {
                        let mutable found = false

                        while not found do
                            let! item = read ()
                            found <- Response.requestId item = Some id
                    }

                for group in [ "first"; "second" ] do
                    let! sent =
                        client.Send(Request.Group("sub", GroupRequest.Subscribe(Some group)), stop.Token)

                    sent |> ok

                    for expected in
                        [
                            ServerFrame.Reply("sub", HostReply.Group(GroupReply.Subscribed(Some(snapshot group))))
                            posted group
                            ServerFrame.Event(
                                HostEvent.GroupUpdated
                                    { snapshot group with
                                        title = "updated"
                                        latest_seq = 1L
                                    }
                            )
                            ServerFrame.Event(HostEvent.GroupDeleted group)
                        ] do
                        let mutable actual = None

                        while actual.IsNone do
                            let! item = read ()

                            match item with
                            | ServerFrame.Event(HostEvent.Host _) -> ()
                            | other -> actual <- Some other

                        Expect.equal
                            actual
                            (Some expected)
                            "snapshot precedes every handoff event in publication order"

                for target in [ Some "missing"; None ] do
                    let! sent =
                        client.Send(Request.Group("clear", GroupRequest.Subscribe target), stop.Token)

                    sent |> ok
                    do! reply "clear"

                    for group in [ "first"; "second"; "missing" ] do
                        transport.Publish(posted group)

                    transport.Publish(ServerFrame.Event(HostEvent.GroupDeleted "cached-group"))
                    let! deleted = read ()

                    Expect.equal
                        deleted
                        (ServerFrame.Event(HostEvent.GroupDeleted "cached-group"))
                        "unsubscribed workspaces invalidate deleted groups"


                do! Task.WhenAll(updates)
                do! client.Close()
            finally
                stop.Cancel()

            let! _ = running.WaitAsync(TimeSpan.FromSeconds 5.)
            return ()
        })

let private integration =
    testList
        "socket input/integration"
        [
            testCaseTask "socket Group posts racing a snapshot follow the subscription reply" subscriptionHandoff
            testCaseTask "socket publication atomically replaces a stale path with a private listener" (fun () ->
                withDirectory "socket-publication-" (fun directory ->
                    task {
                        use _claim = BackendDiscovery.claimSupervisor directory |> ok
                        let path = leaveStaleSocket directory
                        Expect.isFalse (hasSharedHost directory) "the stale socket is not listening"
                        Expect.isTrue (File.Exists path) "discovery leaves replacement to the socket owner"

                        let inode () =
                            match Galatea.UnixFileStatus.pathStatus path with
                            | Some status -> status.inode
                            | None -> failtest "expected a socket at the published path"

                        let stale = inode ()
                        let staging = BackendDiscovery.prepareSocketStaging path |> ok
                        Expect.equal (Path.GetDirectoryName staging) directory "stage in the publication directory"

                        let listening =
                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        let renamed =
                            TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)

                        let deleted =
                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        use watcher =
                            new FileSystemWatcher(directory, "*", NotifyFilter = NotifyFilters.FileName)

                        watcher.Deleted.Add(fun change ->
                            if change.FullPath = path then
                                deleted.TrySetResult() |> ignore)

                        watcher.Renamed.Add(fun change ->
                            if change.FullPath = path then
                                renamed.TrySetResult change.OldFullPath |> ignore)

                        // Linux reports both sides of the rename. FSEvents can coalesce the replacement.
                        watcher.EnableRaisingEvents <- OperatingSystem.IsLinux()

                        use release = new ManualResetEventSlim()
                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 8.)

                        let ready () =
                            listening.SetResult()

                            if not (release.Wait(TimeSpan.FromSeconds 5.)) then
                                failtest "the socket observer did not release the ready callback"

                        use transport = SocketInput.create directory 4 ready stop.Token
                        let handler = handlers transport.Instance (fun _ _ -> failtest "unexpected request")

                        let server = Task.Run<Result<unit, string>>(fun () -> transport.Run(handler))

                        do!
                            withAsyncCleanup
                                (fun () ->
                                    task {
                                        do! waitForListening listening.Task server stop.Token

                                        if watcher.EnableRaisingEvents then
                                            let! source = renamed.Task.WaitAsync stop.Token

                                            Expect.isFalse
                                                deleted.Task.IsCompleted
                                                "the stale socket stayed present until the rename"

                                            Expect.equal
                                                source
                                                staging
                                                "the private staging socket is renamed into place"

                                        Expect.notEqual
                                            (inode ())
                                            stale
                                            "publication replaces the stale socket inode"

                                        Expect.isFalse (File.Exists staging) "publication moves the staging node"

                                        Expect.equal
                                            (File.GetUnixFileMode path)
                                            (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                                            "the endpoint is private immediately on publication"

                                        use! stream = connectSocket path stop.Token
                                        release.Set()
                                        let reader = BoundedLineReader(stream, ClientLimits.maxObjectUtf8Bytes)
                                        let! hello = receive reader stop.Token

                                        Expect.equal
                                            hello
                                            (Protocol.encode (greeting transport.Instance))
                                            "the connection queued at publication receives the new listener's greeting"
                                    })
                                (fun () ->
                                    task {
                                        release.Set()
                                        stop.Cancel()
                                        let! outcome = server.WaitAsync(TimeSpan.FromSeconds 5.)
                                        outcome |> ok
                                    })

                        Expect.isFalse (File.Exists path) "shutdown removes the published path"
                    }))
            testCaseTask "bounded NDJSON reports correlated errors and accepts the next request" (fun () ->
                withBackend 2 (fun root _ path _ _ ->
                    task {
                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
                        use! stream = connectSocket path stop.Token
                        let reader = BoundedLineReader(stream, ClientLimits.maxObjectUtf8Bytes)
                        let! _ = receive reader stop.Token
                        do! send stream "" stop.Token

                        let! invalid =
                            post
                                stream
                                reader
                                "bad"
                                (TestJson.currentFrame
                                    """{"type":"request","id":"bad","op":"session.list","args":{"unknown":true,"include_ended":false,"attention_only":false}}""")

                        Expect.equal (kind invalid) "error" "an invalid request receives a problem"

                        Expect.equal
                            (invalid.GetProperty("error").GetProperty("code").GetString())
                            "invalid_request"
                            "invalid request code"

                        let text = String.replicate 1024 "界"

                        let packet =
                            TestJson.text (
                                TestJson.objectValue
                                    [
                                        "v", box (FrameCodec.version)
                                        "type", box ("request")
                                        "id", box ("unicode")
                                        "op", box ("session.message")
                                        "args",
                                        box (
                                            (TestJson.objectValue
                                                [
                                                    "context_only", box (true)
                                                    "text", box (text)
                                                    "attachments", box ([]: string list)
                                                    "target",
                                                    box (
                                                        (TestJson.objectValue
                                                            [
                                                                "kind", box ("selector")
                                                                "selector", box ("s")
                                                                "setup",
                                                                box ((TestJson.objectValue [ "workdir", box (root) ]))
                                                            ])
                                                    )
                                                ])
                                        )
                                    ]
                            )

                        let! accepted = post stream reader "unicode" packet
                        Expect.equal (kind accepted) "session.message" "Unicode request is decoded as UTF-8"
                        do! send stream " \t\u3000\r" stop.Token
                        do! send stream (String.replicate (ClientLimits.maxObjectUtf8Bytes + 1) "a") stop.Token

                        let mutable eof = false
                        let mutable refused = false

                        while not eof do
                            match! reader.Read stop.Token with
                            | None -> eof <- true
                            | Some line ->
                                let item = parseJson (ok line)

                                if kind item = "host.error" then
                                    let detail = (TestJson.payload item).GetProperty("text").GetString()
                                    Expect.equal detail "Input line exceeds its byte limit." "blank lines are ignored"
                                    refused <- true

                        Expect.isTrue refused "overflow receives a problem before closure"
                    }))
            testCaseTask "Session updates follow the greeting and subscription baseline" (fun () ->
                withDirectory "socket-snapshot-" (fun directory ->
                    task {
                        use _claim = BackendDiscovery.claimSupervisor directory |> ok
                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                        use transport = SocketInput.create directory 1 ignore stop.Token
                        use store = Store.Open(Config.storeDirectory directory)
                        let configuration = ClientSettings.State(directory, Config.parse "{}" |> ok)

                        let settings: Settings =
                            {
                                providerProfile = None
                                instructions = None
                                model = "fake"
                                effort = None
                                workspace = Galatea.Agent.Workspace.Dir(directory, WorkspaceAccess.ReadWrite)
                                extraDirs = []
                                profile = None
                                rawPrompt = false
                                tools = Set.empty
                                mode = PermissionMode.Default
                                escalation = EscalationPolicy.Ask
                            }

                        let session =
                            store.CreateSession(
                                settings,
                                SessionLineage.Root None,
                                Some "before",
                                DateTimeOffset.UtcNow
                            )
                            |> ok

                        let id = BackendProjection.sessionText session.id

                        let services: Services =
                            {
                                model = fun _ _ -> failtest "Rename never invokes the model."
                                availableModels = fun _ _ -> Task.FromResult(Ok [])
                                tools = Fixtures.fixedToolCatalog { adapters = []; shell = None }
                                stop = fun _ _ _ -> Task.FromResult(Ok())

                                close = fun () -> Task.CompletedTask
                            }

                        use! service =
                            AgentService.Open(
                                directory,
                                configuration,
                                store,
                                transport,
                                services,
                                CancellationToken.None
                            )

                        let renaming =
                            TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously)

                        let baselineReady =
                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        let registerBaseline =
                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        let server =
                            transport.Run(
                                { handlers transport.Instance (ClientHandlers.respond (AgentRequests.handle service)) with
                                    sessionSnapshot =
                                        fun request target ->
                                            let baseline = service.SubscribeSession request target
                                            baselineReady.SetResult()
                                            registerBaseline.Task.WaitAsync(stop.Token).GetAwaiter().GetResult()
                                            baseline
                                    groupSnapshot = service.SubscribeGroup
                                    snapshots =
                                        fun () ->
                                            try
                                                use attempted = new ManualResetEventSlim()

                                                let competing =
                                                    Task.Run(fun () ->
                                                        attempted.Set()
                                                        transport.Order ignore)

                                                Expect.isTrue
                                                    (attempted.Wait(TimeSpan.FromSeconds 3.))
                                                    "competing reader started"

                                                Expect.isFalse
                                                    (competing.Wait(TimeSpan.FromMilliseconds 50.))
                                                    "snapshot acquisition excludes another publication reader"

                                                // Rename can commit while the snapshot holds its publication. Run it
                                                // on a dedicated thread so the blocked snapshot needs no pool work.
                                                let rename =
                                                    Task.Factory.StartNew(
                                                        Action(fun () ->
                                                            store.UpdateSession(
                                                                session.id,
                                                                fun s -> { s with title = Some "after" }
                                                            )
                                                            |> ignore

                                                            service.PublishSession session.id),
                                                        stop.Token,
                                                        TaskCreationOptions.LongRunning,
                                                        TaskScheduler.Default
                                                    )

                                                Expect.isTrue
                                                    (SpinWait.SpinUntil(
                                                        (fun () ->
                                                            store.Session session.id |> Option.bind _.title =
                                                                Some "after"),
                                                        TimeSpan.FromSeconds 5.
                                                    ))
                                                    "Rename commits while connect holds the publication lock"

                                                renaming.SetResult rename
                                                AgentRequests.snapshots service ()
                                            with error ->
                                                renaming.TrySetException error |> ignore
                                                reraise ()
                                }
                            )

                        do!
                            withAsyncCleanup
                                (fun () ->
                                    task {
                                        use! stream = connectSocket (sharedSocketPath directory) stop.Token
                                        let reader = BoundedLineReader(stream, ClientLimits.maxObjectUtf8Bytes)

                                        let! request = renaming.Task.WaitAsync stop.Token
                                        do! request.WaitAsync stop.Token

                                        let read () =
                                            task {
                                                let! line = receive reader stop.Token

                                                return
                                                    ClientProtocol.readFrame ClientLimits.maxObjectUtf8Bytes line
                                                    |> ok
                                            }

                                        let! host = read ()

                                        Expect.equal
                                            host
                                            (ServerFrame.Event(
                                                HostEvent.Host
                                                    {
                                                        instance = transport.Instance
                                                        storeId = store.StoreId
                                                    }
                                            ))
                                            "host greeting is first"

                                        let title () =
                                            task {
                                                match! read () with
                                                | ServerFrame.Event(HostEvent.SummaryUpdated entry) when
                                                    entry.snapshot.session = id
                                                    ->
                                                    return entry.snapshot.title
                                                | notification ->
                                                    return failtestf "Expected Session snapshot, got %O" notification
                                            }

                                        let! notice = read ()

                                        Expect.equal
                                            notice
                                            (ServerFrame.Event(
                                                HostEvent.StartupNotice(
                                                    transport.Instance,
                                                    0,
                                                    List.exactlyOne service.Notices
                                                )
                                            ))
                                            "the startup notice belongs to the initial handshake"

                                        let! live = title ()

                                        Expect.equal live (Some "after") "the live Rename follows the handshake"

                                        let marker =
                                            ServerFrame.Event(
                                                HostEvent.StartupNotice(transport.Instance, 1, "after Rename")
                                            )

                                        transport.Publish marker
                                        let! next = read ()
                                        Expect.equal next marker "no stale or duplicate summaries follow"

                                        do!
                                            send
                                                stream
                                                (ClientProtocol.encode (Request.SubscribeSession("detail", id)))
                                                stop.Token

                                        do! baselineReady.Task.WaitAsync stop.Token

                                        let publishing =
                                            try
                                                let committed =
                                                    store.UpdateSession(
                                                        session.id,
                                                        fun s -> { s with title = Some "newer" }
                                                    )

                                                Expect.isSome committed "the next rename commits before registration"
                                                Task.Run(fun () -> service.PublishSession session.id)
                                            finally
                                                registerBaseline.SetResult()

                                        let! subscribed = read ()

                                        Expect.equal
                                            subscribed
                                            (ServerFrame.Reply("detail", HostReply.Subscribed(Some id)))
                                            "receipt first"

                                        let detail () =
                                            task {
                                                match! read () with
                                                | ServerFrame.Event(HostEvent.Session detail) -> return detail
                                                | other -> return failtestf "Expected Session detail, got %O" other
                                            }

                                        let! baseline = detail ()

                                        Expect.equal
                                            baseline.title
                                            (Some "after")
                                            "registration captured the earlier observation"

                                        let! changed = title ()

                                        Expect.equal
                                            changed
                                            (Some "newer")
                                            "the committed summary follows the baseline"

                                        let! updated = detail ()

                                        Expect.equal
                                            updated.title
                                            (Some "newer")
                                            "the live detail follows the baseline"

                                        Expect.isTrue
                                            (updated.revision > baseline.revision)
                                            "revisions increase in wire order"

                                        do! publishing.WaitAsync stop.Token
                                    })
                                (fun () ->
                                    task {
                                        stop.Cancel()
                                        let! result = server
                                        Expect.isOk result "the server shuts down"
                                    })
                    }))
            testCaseTask "snapshots precede live publications and excess connections are closed" (fun () ->
                withDirectory "socket-limit-" (fun directory ->
                    task {
                        use _claim = BackendDiscovery.claimSupervisor directory |> ok
                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
                        use transport = SocketInput.create directory 1 ignore stop.Token

                        let initial =
                            ServerFrame.Event(HostEvent.StartupNotice(transport.Instance, 0, "snapshot"))

                        let live = ServerFrame.Event(HostEvent.StartupNotice(transport.Instance, 1, "live"))
                        let handler = handlers transport.Instance (fun _ _ -> Task.FromResult live)

                        let server =
                            transport.Run(
                                { handler with
                                    snapshots =
                                        fun () ->
                                            Expect.equal
                                                transport.Clients
                                                1
                                                "the connection is admitted before snapshots"

                                            [ greeting transport.Instance; initial ]
                                }
                            )

                        do!
                            withAsyncCleanup
                                (fun () ->
                                    task {
                                        let path = sharedSocketPath directory
                                        use! first = connectSocket path stop.Token
                                        let reader = BoundedLineReader(first, ClientLimits.maxObjectUtf8Bytes)
                                        let! hello = receive reader stop.Token

                                        Expect.equal
                                            hello
                                            (Protocol.encode (greeting transport.Instance))
                                            "host greeting starts the snapshot"

                                        transport.Publish live
                                        let! snapshot = receive reader stop.Token
                                        let! publication = receive reader stop.Token

                                        Expect.equal
                                            snapshot
                                            (Protocol.encode initial)
                                            "initial snapshot arrives before live events"

                                        Expect.equal
                                            publication
                                            (Protocol.encode live)
                                            "live event follows the snapshots"

                                        use! extra = connectSocket path stop.Token
                                        let extraReader = BoundedLineReader(extra, ClientLimits.maxObjectUtf8Bytes)
                                        let! rejection = receive extraReader stop.Token

                                        match
                                            ClientProtocol.readFrame ClientLimits.maxObjectUtf8Bytes rejection |> ok
                                        with
                                        | ServerFrame.Problem problem ->
                                            Expect.equal
                                                problem.code
                                                ProblemCode.Unavailable
                                                "capacity is an explicit handshake refusal"
                                        | other -> failtestf "Expected rejection, got %O" other

                                        let! excess = extraReader.Read stop.Token
                                        Expect.isNone excess "excess connection is closed"

                                        first.Dispose()

                                        do!
                                            eventually 5. "the disconnected client is removed" (fun () ->
                                                transport.Clients = 0)

                                        use! later = connectSocket path stop.Token
                                        let laterReader = BoundedLineReader(later, ClientLimits.maxObjectUtf8Bytes)
                                        let! hello = receive laterReader stop.Token

                                        Expect.equal
                                            hello
                                            (Protocol.encode (greeting transport.Instance))
                                            "the next client can attach"
                                    })
                                (fun () ->
                                    task {
                                        do! transport.Complete()
                                        let! outcome = server
                                        Expect.isOk outcome "explicit completion shuts down the listener"
                                        Expect.isFalse (File.Exists(sharedSocketPath directory)) "socket is unlinked"
                                    })
                    }))
            testCaseTask "quit interrupts a pending request and both replies precede closure" (fun () ->
                withDirectory "socket-quit-" (fun directory ->
                    task {
                        use _claim = BackendDiscovery.claimSupervisor directory |> ok
                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
                        use transport = SocketInput.create directory 2 ignore stop.Token

                        let entered =
                            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                        let handler =
                            handlers transport.Instance (fun request cancellation ->
                                task {
                                    match request with
                                    | Request.QuitAgent id ->
                                        stop.Cancel()
                                        return ServerFrame.Reply(id, HostReply.Quitting)
                                    | _ ->
                                        entered.SetResult()
                                        do! Task.Delay(Timeout.Infinite, cancellation)
                                        return failwith "the request should be cancelled"
                                })

                        let server = transport.Run(handler)

                        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
                        use! stream = connectSocket (sharedSocketPath directory) deadline.Token
                        let reader = BoundedLineReader(stream, ClientLimits.maxObjectUtf8Bytes)
                        let! _ = receive reader deadline.Token

                        do!
                            send
                                stream
                                (ClientProtocol.encode (Request.Sessions("pending", SessionsQuery.empty)))
                                deadline.Token

                        do! entered.Task.WaitAsync deadline.Token

                        do! send stream (ClientProtocol.encode (Request.QuitAgent "quit")) deadline.Token

                        let! a = receive reader deadline.Token
                        let! b = receive reader deadline.Token

                        let! stopping = receive reader deadline.Token

                        let replies =
                            [ a; b; stopping ]
                            |> List.map (ClientProtocol.readFrame ClientLimits.maxObjectUtf8Bytes >> ok)

                        Expect.contains
                            replies
                            (ServerFrame.Reply("quit", HostReply.Quitting))
                            "quit reply reaches its requester"

                        Expect.contains replies (ServerFrame.Event HostEvent.Stopping) "shutdown is announced"

                        Expect.isTrue
                            (replies
                             |> List.exists (function
                                 | ServerFrame.Problem problem ->
                                     problem.id = Some "pending" && problem.code = ProblemCode.Unavailable
                                 | _ -> false))
                            "host shutdown answers the interrupted request"

                        let! eof = reader.Read deadline.Token
                        Expect.isNone eof "replies precede EOF"
                        let! outcome = server
                        Expect.isOk outcome "host shutdown succeeds"
                    }))
            testCaseTask "subscription snapshot faults reply on the same socket" (fun () ->
                withDirectory "socket-snapshot-" (fun directory ->
                    task {
                        use _claim = BackendDiscovery.claimSupervisor directory |> ok
                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
                        use transport = SocketInput.create directory 1 ignore stop.Token

                        let handler = handlers transport.Instance (fun _ _ -> failtest "unexpected request")

                        let sessionSnapshot _ (target: string option) =
                            if target.IsSome then
                                invalidOp "fixture Session snapshot fault"

                            target, None

                        let groupSnapshot (target: string option) =
                            if target.IsSome then
                                invalidOp "fixture Group snapshot fault"

                            Ok None

                        let server =
                            transport.Run(
                                { handler with
                                    sessionSnapshot = sessionSnapshot
                                    groupSnapshot = groupSnapshot
                                }
                            )

                        try
                            let! path = ready directory server
                            use! stream = connectSocket path stop.Token
                            let reader = BoundedLineReader(stream, ClientLimits.maxObjectUtf8Bytes)

                            for request in
                                [
                                    Request.Subscribe("selector", Some "main")
                                    Request.SubscribeSession("session", "a")
                                    Request.Group("group", GroupRequest.Subscribe(Some "g"))
                                ] do
                                let! reply = post stream reader (Request.id request) (ClientProtocol.encode request)
                                Expect.equal (kind reply) "error" "fault remains correlated"

                                Expect.equal
                                    (reply.GetProperty("error").GetProperty("code").GetString())
                                    "internal"
                                    "fault is internal"

                            let! reply =
                                post stream reader "clear" (ClientProtocol.encode (Request.Subscribe("clear", None)))

                            Expect.equal
                                (kind reply)
                                "session.subscribe"
                                "subscriptions still work on the same socket"
                        finally
                            stop.Cancel()

                        let! outcome = server
                        Expect.isOk outcome "snapshot faults leave the listener healthy"
                    }))
            testCaseTask "a storage fault stops the listener and releases the socket" (fun () ->
                withDirectory "socket-storage-" (fun directory ->
                    task {
                        use _claim = BackendDiscovery.claimSupervisor directory |> ok
                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
                        use transport = SocketInput.create directory 1 ignore stop.Token
                        let fault = SqliteException("fixture storage failure", 10)
                        let mutable failure = None

                        let handler =
                            handlers transport.Instance (fun _ _ -> Task.FromException<ServerFrame>(fault))

                        let server =
                            transport.Run(
                                { handler with
                                    failed = fun error -> failure <- Some error
                                }
                            )

                        let path = sharedSocketPath directory
                        use! stream = connectSocket path stop.Token
                        let reader = BoundedLineReader(stream, ClientLimits.maxObjectUtf8Bytes)

                        let! reply =
                            post
                                stream
                                reader
                                "fault"
                                (ClientProtocol.encode (Request.Sessions("fault", SessionsQuery.empty)))

                        Expect.equal (kind reply) "error" "a fault is correlated to the request"

                        do!
                            throwsTask<SqliteException>
                                (fun () ->
                                    task {
                                        let! _ = server.WaitAsync stop.Token
                                        return ()
                                    })
                                "storage failure reaches the host"

                        Expect.equal failure (Some(fault :> exn)) "host failure handler is called"
                        Expect.isFalse (File.Exists path) "fault shutdown removes the socket"
                    }))
            testCaseTask "quit acknowledges shutdown and preserves the Session in the store" (fun () ->
                withBackend 2 (fun root directory path server _ ->
                    task {
                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
                        use! stream = connectSocket path stop.Token
                        let reader = BoundedLineReader(stream, ClientLimits.maxObjectUtf8Bytes)

                        let message =
                            TestJson.text (
                                TestJson.objectValue
                                    [
                                        "v", box (FrameCodec.version)
                                        "type", box ("request")
                                        "id", box ("first")
                                        "op", box ("session.message")
                                        "args",
                                        box (
                                            (TestJson.objectValue
                                                [
                                                    "text", box ("saved context")
                                                    "context_only", box (true)
                                                    "attachments", box ([]: string list)
                                                    "target",
                                                    box (
                                                        (TestJson.objectValue
                                                            [
                                                                "kind", box ("selector")
                                                                "selector", box ("main")
                                                                "setup",
                                                                box ((TestJson.objectValue [ "workdir", box (root) ]))
                                                            ])
                                                    )
                                                ])
                                        )
                                    ]
                            )

                        let! added = post stream reader "first" message
                        Expect.equal (kind added) "session.message" "the host admits the Session"
                        let session = (TestJson.payload added).GetProperty("session").GetString() |> nonNull

                        let! reply =
                            post stream reader "quit" (ClientProtocol.encode (Request.QuitAgent "quit"))

                        Expect.equal (kind reply) "host.quit" "the host acknowledges shutdown"
                        let! outcome = server.WaitAsync stop.Token
                        Expect.isOk outcome "quit stops the host"
                        Expect.isFalse (File.Exists path) "shutdown unlinks the socket"

                        use _claim = BackendDiscovery.claimSupervisor directory |> ok
                        use store = Galatea.Agent.Store.Open(Path.Combine(directory, "agent"))
                        let saved = store.Session(Galatea.Agent.SessionId session)
                        Expect.isSome saved "the Session persists"
                        Expect.isFalse saved.Value.closed "quit leaves the Session available"
                    }))
            testCaseTask
                "a shared client immediately reconnects at capacity while another client stays connected"
                (fun () ->
                    withBackend 2 (fun _ directory path _ _ ->
                        task {
                            use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                            use! writer = connectSocket path deadline.Token
                            let writerReader = BoundedLineReader(writer, ClientLimits.maxObjectUtf8Bytes)
                            let! _ = receive writerReader deadline.Token
                            let! attached = SocketClientConnection.AttachRunning(directory, deadline.Token)
                            let mutable connection = attached |> ok

                            do!
                                withAsyncCleanup
                                    (fun () ->
                                        task {
                                            for _ in 1..10 do
                                                do! connection.Close()
                                                let! reconnected = connection.Reconnect deadline.Token
                                                connection <- reconnected |> ok

                                            let! reply =
                                                post
                                                    writer
                                                    writerReader
                                                    "still-live"
                                                    (ClientProtocol.encode (
                                                        Request.Sessions("still-live", SessionsQuery.empty)
                                                    ))

                                            Expect.equal
                                                (kind reply)
                                                "session.list"
                                                "the original writer stays connected"
                                        })
                                    (fun () -> task { do! connection.Close() })
                        }))
            testCaseTask "shared client repairs another windows messages after a multi-page disconnect gap"
            <| fun () ->
                task {
                    do!
                        withBackend 2 (fun root directory path _ _ ->
                            task {
                                use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 12.)
                                use! writer = Fixtures.connectSocket path deadline.Token
                                let writerReader = BoundedLineReader(writer, ClientLimits.maxObjectUtf8Bytes)
                                let! awaited20 = SocketClientConnection.AttachRunning(directory, deadline.Token)
                                let awaited20 = awaited20 |> Result.defaultWith failtest
                                let mutable connection = awaited20
                                let mutable state = ClientState.create root "main"
                                let queries = ResizeArray<ConversationQuery>()

                                let apply event =
                                    task {
                                        let next, effects = (ClientTransition.update 0L) event state
                                        state <- next

                                        for effect in effects do
                                            match effect with
                                            | ClientEffect.Send request ->
                                                match request with
                                                | Request.ReadHistory(_,
                                                                      {
                                                                          view = HistoryReadView.Conversation query
                                                                      }) -> queries.Add query
                                                | _ -> ()

                                                let! awaited21 = connection.Send(request, deadline.Token)
                                                awaited21 |> ok
                                            | _ -> ()

                                        return ()
                                    }

                                let readUntil predicate =
                                    task {
                                        while not (predicate ()) do
                                            let! awaited22 = connection.Read(deadline.Token)

                                            let packet =
                                                awaited22
                                                |> Option.defaultWith (fun () -> failtest "subscription ended")
                                                |> ok

                                            do! apply (ClientEvent.Received packet)

                                        return ()
                                    }

                                let hasMessage message =
                                    (ClientState.conversation state).items
                                    |> Map.exists (fun _ item ->
                                        (item.kind = ItemKind.User || item.kind = ItemKind.Context)
                                        && item.text = message)

                                let submit id text =
                                    task {
                                        let! receipt =
                                            post
                                                writer
                                                writerReader
                                                id
                                                (TestJson.text (
                                                    if id = "first" then
                                                        (TestJson.objectValue
                                                            [
                                                                "v", box (FrameCodec.version)
                                                                "type", box ("request")
                                                                "id", box (id)
                                                                "op", box ("session.message")
                                                                "args",
                                                                box (
                                                                    (TestJson.objectValue
                                                                        [
                                                                            "text", box (text)
                                                                            "attachments", box ([]: string list)
                                                                            "context_only", box (false)
                                                                            "target",
                                                                            box (
                                                                                (TestJson.objectValue
                                                                                    [
                                                                                        "kind", box ("selector")
                                                                                        "selector", box ("main")
                                                                                        "setup",
                                                                                        box (
                                                                                            (TestJson.objectValue
                                                                                                [
                                                                                                    "workdir",
                                                                                                    box (root)
                                                                                                ])
                                                                                        )
                                                                                    ])
                                                                            )
                                                                        ])
                                                                )
                                                            ])
                                                        |> TestJson.node
                                                    else
                                                        // Context-only input accumulates without starting steps,
                                                        // so history grows by pages while the client is away.
                                                        (TestJson.objectValue
                                                            [
                                                                "v", box (FrameCodec.version)
                                                                "type", box ("request")
                                                                "id", box (id)
                                                                "op", box ("session.message")
                                                                "args",
                                                                box (
                                                                    (TestJson.objectValue
                                                                        [
                                                                            "text", box (text)
                                                                            "context_only", box (true)
                                                                            "attachments", box ([]: string list)
                                                                            "target",
                                                                            box (
                                                                                (JsonElement.Parse
                                                                                    """{"kind":"selector","selector":"main","setup":{}}""")
                                                                            )
                                                                        ])
                                                                )
                                                            ])
                                                        |> TestJson.node
                                                ))


                                        Expect.equal
                                            (kind receipt)
                                            "session.message"
                                            ("writer admission succeeds: " + receipt.GetRawText())

                                        return (TestJson.payload receipt).GetProperty("sequence").GetInt64()
                                    }

                                return!
                                    (Galatea.TestSupport.withAsyncCleanup
                                        (fun () ->
                                            task {
                                                let! sent =
                                                    connection.Send(
                                                        Request.Subscribe("sub", Some "main"),
                                                        deadline.Token
                                                    )

                                                sent |> ok
                                                let mutable subscribed = false

                                                while not subscribed do
                                                    let! item = connection.Read deadline.Token

                                                    match
                                                        item
                                                        |> Option.defaultWith (fun () -> failtest "connection ended")
                                                        |> ok
                                                    with
                                                    | ServerFrame.Reply("sub", HostReply.Subscribed(Some _)) ->
                                                        subscribed <- true
                                                    | other -> do! apply (ClientEvent.Received other)

                                                let! awaited25 = submit "first" "message from another window"
                                                awaited25 |> ignore

                                                do! readUntil (fun () -> hasMessage "message from another window")


                                                do!
                                                    apply (
                                                        ClientEvent.Act(
                                                            ClientAction.SetEditor(
                                                                (EditorKey.Message "main"),
                                                                Galatea.Terminal.TextEditor("local unsent draft")
                                                            )
                                                        )
                                                    )

                                                do! apply (ClientEvent.Disconnected "test gap")
                                                do! connection.Close()

                                                let mutable lastPosition = 0L

                                                for index in 1..45 do
                                                    let! awaited31 =
                                                        submit ("gap-" + string index) ("gap message " + string index)

                                                    lastPosition <- awaited31

                                                queries.Clear()

                                                let! awaited32 = connection.Reconnect deadline.Token

                                                connection <- awaited32 |> ok

                                                let! sent =
                                                    connection.Send(
                                                        Request.Subscribe("resub", Some "main"),
                                                        deadline.Token
                                                    )

                                                sent |> ok
                                                do! apply ClientEvent.Reconnected

                                                do!
                                                    readUntil (fun () ->
                                                        [ 1..45 ]
                                                        |> List.forall (fun index ->
                                                            hasMessage ("gap message " + string index)))


                                                do!
                                                    readUntil (fun () ->
                                                        (ClientState.conversation state).historyThrough
                                                        |> Option.exists (fun position -> position >= lastPosition))


                                                Expect.isTrue
                                                    (queries
                                                     |> Seq.exists (fun query ->
                                                         query.after.IsSome && query.cursor.IsSome))
                                                    "reconnect reads all missing pages, not only the newest page"

                                                Expect.equal
                                                    state.interaction.editors[(EditorKey.Message "main")].Text
                                                    "local unsent draft"
                                                    "another client's input preserves this window's draft"

                                                for index in 1..45 do
                                                    let count =
                                                        (ClientState.conversation state).items
                                                        |> Map.toList
                                                        |> List.filter (fun (_, item) ->
                                                            (item.kind = ItemKind.User
                                                             || item.kind = ItemKind.Context)
                                                            && item.text = "gap message " + string index)
                                                        |> List.length

                                                    Expect.equal count 1 "each missing message appears once"

                                                return ()
                                            })
                                        (fun () -> task { return! connection.Close() }))
                            })

                }

            testCaseTask "side requests share a capacity and keep their socket counted through cleanup" (fun () ->
                withDirectory "socket-cleanup-" (fun directory ->
                    task {
                        use _claim = BackendDiscovery.claimSupervisor directory |> ok
                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
                        use transport = SocketInput.create directory 2 ignore stop.Token

                        let mutable started = 0

                        let cancelling =
                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        let finish =
                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        let handler =
                            handlers transport.Instance (fun request cancellation ->
                                task {
                                    use _registration =
                                        cancellation.Register(fun () -> cancelling.TrySetResult() |> ignore)

                                    Interlocked.Increment(&started) |> ignore
                                    do! finish.Task
                                    return ServerFrame.Reply(Request.id request, HostReply.Quitting)
                                })

                        let server = transport.Run(handler)

                        do!
                            withAsyncCleanup
                                (fun () ->
                                    task {
                                        use! stream = connectSocket (sharedSocketPath directory) stop.Token
                                        let reader = BoundedLineReader(stream, ClientLimits.maxObjectUtf8Bytes)
                                        let! _ = receive reader stop.Token

                                        for index in 1..8 do
                                            let request = Request.Btw($"side-{index}", "session", "why?")
                                            do! send stream (ClientProtocol.encode request) stop.Token

                                        let modelList =
                                            Request.Settings("models", SettingsRequest.AvailableModels None)

                                        let! rejection =
                                            post stream reader "models" (ClientProtocol.encode modelList)

                                        let error = rejection.GetProperty "error"

                                        Expect.equal
                                            (error.GetProperty("code").GetString())
                                            "unavailable"
                                            "shared cap"

                                        Expect.equal
                                            (error.GetProperty("text").GetString())
                                            "This connection has too many pending requests."
                                            "model-list overload has a request error"

                                        Expect.equal (Volatile.Read(&started)) 8 "only eight handlers start"

                                        stream.Dispose()
                                        do! cancelling.Task.WaitAsync stop.Token
                                        Expect.equal transport.Clients 1 "release waits for side-question cleanup"
                                        finish.SetResult()
                                        do! eventually 5. "last client's cleanup" (fun () -> transport.Clients = 0)
                                    })
                                (fun () ->
                                    task {
                                        finish.TrySetResult() |> ignore
                                        stop.Cancel()
                                        let! outcome = server
                                        outcome |> ok
                                    })
                    }))
            testCaseTask "the initial idle grace starts when the listener becomes ready" (fun () ->
                withDirectory "socket-grace-" (fun directory ->
                    task {
                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 8.)

                        let listening =
                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        let mutable ticks = 0L
                        let grace = TimeSpan.FromMilliseconds 250.

                        let clock =
                            { new TimeProvider() with
                                override _.TimestampFrequency = TimeSpan.TicksPerSecond
                                override _.GetTimestamp() = Volatile.Read(&ticks)
                            }

                        let factory dir config token =
                            task {
                                let! result = Fixtures.services dir config token
                                Volatile.Write(&ticks, grace.Ticks * 2L)
                                return result
                            }

                        let server =
                            AgentBackend.startWithClock
                                clock
                                HostLimits.maxClients
                                factory
                                directory
                                (Some grace)
                                ignore
                                listening.SetResult
                                stop.Token

                        do!
                            withAsyncCleanup
                                (fun () ->
                                    task {
                                        do! waitForListening listening.Task server stop.Token

                                        Expect.isFalse
                                            server.IsCompleted
                                            "pre-listen startup time does not exhaust the grace"

                                        Volatile.Write(&ticks, grace.Ticks * 3L)
                                        let! outcome = server.WaitAsync stop.Token
                                        Expect.isOk outcome "an unattached listener retires after its grace"

                                        Expect.isFalse
                                            (File.Exists(sharedSocketPath directory))
                                            "the unused listener is removed"
                                    })
                                (fun () ->
                                    task {
                                        stop.Cancel()
                                        let! _ = server
                                        return ()
                                    })
                    }))
            testCaseTask "detached work commits before the background host retires" (fun () ->
                withDirectory "socket-drain-" (fun root ->
                    task {
                        let directory = Path.Combine(root, "data")
                        AgentDirectory.initialize directory
                        let session = SessionId "drain"

                        do
                            use store = Store.Open(Config.storeDirectory directory)

                            let settings =
                                {
                                    providerProfile = None
                                    instructions = None
                                    model = "fixture"
                                    effort = None
                                    workspace = Galatea.Agent.Workspace.Dir(root, WorkspaceAccess.ReadWrite)
                                    extraDirs = []
                                    profile = None
                                    rawPrompt = false
                                    tools = Set.empty
                                    mode = PermissionMode.Default
                                    escalation = EscalationPolicy.Ask
                                }

                            store.CreateSession(
                                settings,
                                SessionLineage.Root None,
                                None,
                                DateTimeOffset.UtcNow,
                                session
                            )
                            |> ok
                            |> ignore

                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 8.)

                        let listening =
                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        let started =
                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        let finish =
                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        let factory dir config token =
                            task {
                                let! result = Fixtures.services dir config token

                                return
                                    result
                                    |> Result.map (fun services ->
                                        { services with
                                            model =
                                                fun thinking settings ->
                                                    let echo = services.model thinking settings

                                                    {
                                                        stream =
                                                            fun request onDelta cancellation ->
                                                                task {
                                                                    started.SetResult()
                                                                    do! finish.Task.WaitAsync cancellation
                                                                    return! echo.stream request onDelta cancellation
                                                                }
                                                    }
                                        })
                            }

                        let server =
                            AgentBackend.start
                                factory
                                directory
                                (Some(TimeSpan.FromMinutes 5.))
                                ignore
                                listening.SetResult
                                stop.Token

                        do!
                            withAsyncCleanup
                                (fun () ->
                                    task {
                                        do! waitForListening listening.Task server stop.Token
                                        use! stream = connectSocket (sharedSocketPath directory) stop.Token
                                        let reader = BoundedLineReader(stream, ClientLimits.maxObjectUtf8Bytes)

                                        let! reply =
                                            post
                                                stream
                                                reader
                                                "turn"
                                                (TestJson.currentFrame
                                                    """{"type":"request","id":"turn","op":"session.message","args":{"text":"finish after disconnect","attachments":[],"context_only":false,"target":{"kind":"session","id":"drain"}}}""")

                                        Expect.equal
                                            (kind reply)
                                            "session.message"
                                            "work is admitted before detaching"

                                        do! started.Task.WaitAsync stop.Token
                                        stream.Dispose()
                                        Expect.isFalse server.IsCompleted "active work keeps the detached host alive"
                                        finish.SetResult()

                                        let! outcome = server.WaitAsync stop.Token
                                        Expect.isOk outcome "the background host drains and exits"

                                        use store = Store.Open(Config.storeDirectory directory)

                                        match (store.Log session |> List.last).message.body with
                                        | MessageBody.Assistant turn ->
                                            Expect.equal
                                                turn.parts
                                                [ Part.Text "finish after disconnect" ]
                                                "the step commits before host retirement"
                                        | other -> failtestf "Expected a stored assistant response, got %O" other
                                    })
                                (fun () ->
                                    task {
                                        finish.TrySetResult() |> ignore
                                        stop.Cancel()
                                        let! _ = server
                                        return ()
                                    })
                    }))
            testCaseTask
                "a background host exits after its last admitted client without waiting for startup grace"
                (fun () ->
                    withDirectory "galatea-idle-" (fun root ->
                        task {
                            let directory = Path.Combine(root, "data")
                            use stop = new CancellationTokenSource(TimeSpan.FromSeconds 8.)

                            let listening =
                                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            let server =
                                AgentBackend.start
                                    Fixtures.services
                                    directory
                                    (Some(TimeSpan.FromMinutes 5.))
                                    ignore
                                    listening.SetResult
                                    stop.Token

                            do!
                                withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! waitForListening listening.Task server stop.Token
                                            let! first = SocketClientConnection.AttachRunning(directory, stop.Token)
                                            let! last = SocketClientConnection.AttachRunning(directory, stop.Token)
                                            let first, last = first |> ok, last |> ok

                                            do!
                                                withAsyncCleanup
                                                    (fun () ->
                                                        task {
                                                            do! first.Close()

                                                            let! answered =
                                                                Galatea.App.CliRequest.send
                                                                    last
                                                                    stop.Token
                                                                    (Request.HostStatus("attached", None, None))

                                                            Expect.isOk
                                                                answered
                                                                "remaining client can still request status"
                                                        })
                                                    (fun () -> task { do! last.Close() })

                                            do! first.Close()
                                            let! outcome = server.WaitAsync stop.Token
                                            Expect.isOk outcome "idle exit succeeds before startup grace expires"

                                            Expect.isFalse
                                                (File.Exists(sharedSocketPath directory))
                                                "idle exit unlinks the socket"
                                        })
                                    (fun () ->
                                        task {
                                            stop.Cancel()
                                            let! _ = server
                                            return ()
                                        })
                        }))
        ]


let tests =
    testList
        "socket lifecycle"
        [
            testList
                "unit"
                [
                    testCase "idle shutdown revalidates the admission generation before sealing"
                    <| fun () ->
                        let admissions = SocketInput.Admissions()
                        let count, everAdmitted, before = admissions.Snapshot()

                        Expect.equal
                            (count, everAdmitted)
                            (0, false)
                            "first-connection grace applies only before admission"

                        Expect.isTrue (admissions.TryAdmit()) "an arriving connection wins before sealing"
                        Expect.isTrue before.IsCompleted "admission wakes the watcher"
                        Expect.isFalse (admissions.TrySeal before) "an active client rules out idle shutdown"

                        let count, everAdmitted, during = admissions.Snapshot()
                        Expect.equal (count, everAdmitted) (1, true) "the connected client is counted"
                        admissions.Release()
                        Expect.isTrue during.IsCompleted "the last release wakes the idle watcher"

                        Expect.isFalse
                            (admissions.TrySeal before)
                            "even a completed connection invalidates the old observation"

                        let count, everAdmitted, after = admissions.Snapshot()
                        Expect.equal (count, everAdmitted) (0, true) "grace does not restart after release"
                        Expect.isTrue (admissions.TrySeal after) "the current idle observation seals the listener"
                        Expect.isFalse (admissions.TryAdmit()) "a retired transport admits no new connections"
                ]
            integration
        ]
