module Galatea.App.SocketInputTests

open System
open System.IO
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

let private withBackend maximum action =
    withDirectory "socket-host-" (fun root ->
        task {
            let directory = Path.Combine(root, "data")
            use stop = new CancellationTokenSource()

            let server =
                TestAgentBackend.standalone
                    Fixtures.services
                    directory
                    (fun _ -> SocketInput.create directory maximum ignore)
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

            if ClientJson.notificationId item = Some id then
                reply <- Some item

        return reply.Value
    }

let private kind (item: JsonElement) =
    item.GetProperty("kind").GetString() |> nonNull

let private greeting instance =
    Notification.Host
        { instance = instance
          mode = HostMode.Shared }

let private handlers instance request =
    { request = request
      failed = ignore
      stop = ignore
      snapshots = fun () -> [ greeting instance ] }

let private subscriptionHandoff socket =
    withDirectory "channel-handoff-" (fun directory ->
        task {
            use stop = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

            let snapshot channel : ChannelSnapshot =
                { channel_id = channel
                  kind = ChannelKind.Group
                  title = channel
                  ttl_budget = 6
                  coordinator = None
                  archived = false
                  created_at = 0L
                  updated_at = 0L
                  latest_seq = 0L
                  members = [] }

            let posted channel =
                let message: ChannelMessage =
                    { channel_id = channel
                      seq = 1L
                      id = "post"
                      sender_kind = ChannelActorKind.Human
                      sender_id = "user"
                      session_id = None
                      handle = "user"
                      content = "during handoff"
                      mentions = []
                      created_at = 0L }

                Notification.ChannelMessage(channel, None, "user", message)

            let connection =
                TaskCompletionSource<IClientConnection>(TaskCreationOptions.RunContinuationsAsynchronously)

            let finished =
                TaskCompletionSource<Result<unit, string>>(TaskCreationOptions.RunContinuationsAsynchronously)

            use transport: ClientTransport =
                if socket then
                    SocketInput.create directory 1 ignore
                else
                    InProcessTransport.create (fun client _ _ ->
                        connection.SetResult client
                        finished.Task)

            let handle request cancellation =
                task {
                    match request with
                    | Request.Channel(id, ChannelRequest.Subscribe(Some channel)) when channel <> "missing" ->
                        let captured = snapshot channel

                        do!
                            Task.Run(
                                Action(fun () ->
                                    transport.Publish(posted channel)

                                    transport.Publish(
                                        Notification.ChannelUpdated
                                            { captured with
                                                title = "updated"
                                                latest_seq = 1L }
                                    )

                                    transport.Publish(Notification.ChannelDeleted channel)),
                                cancellation
                            )

                        return Notification.Channel(id, ChannelReply.Subscribed(Some captured))
                    | Request.Channel(id, ChannelRequest.Subscribe None) ->
                        return Notification.Channel(id, ChannelReply.Subscribed None)
                    | _ ->
                        return
                            Notification.Problem
                                { id = Some(Request.id request)
                                  session = None
                                  code = ProblemCode.Refused
                                  text = "missing channel" }
                }

            let running = transport.Run(handlers transport.Instance handle, stop.Token)

            try
                let! client =
                    task {
                        if socket then
                            let! path = ready directory running
                            let! attached = SocketClientConnection.Attach(directory, path, stop.Token)
                            return attached |> ok
                        else
                            return! connection.Task.WaitAsync(stop.Token)
                    }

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

                for channel in [ "first"; "second" ] do
                    let! sent = client.Send(Request.Channel("sub", ChannelRequest.Subscribe(Some channel)), stop.Token)
                    sent |> ok

                    for expected in
                        [ Notification.Channel("sub", ChannelReply.Subscribed(Some(snapshot channel)))
                          posted channel
                          Notification.ChannelUpdated
                              { snapshot channel with
                                  title = "updated"
                                  latest_seq = 1L }
                          Notification.ChannelDeleted channel ] do
                        let mutable actual = None

                        while actual.IsNone do
                            let! item = read ()

                            match item with
                            | Notification.Host _ -> ()
                            | other -> actual <- Some other

                        Expect.equal
                            actual
                            (Some expected)
                            "snapshot precedes every handoff event in publication order"

                for target in [ Some "missing"; None ] do
                    let! sent = client.Send(Request.Channel("clear", ChannelRequest.Subscribe target), stop.Token)
                    sent |> ok
                    do! reply "clear"

                    for channel in [ "first"; "second"; "missing" ] do
                        transport.Publish(posted channel)

                    let marker = Notification.StartupNotice(transport.Instance, 0, "cleared")
                    transport.Publish marker
                    let! next = read ()
                    Expect.equal next marker "refusal and unsubscribe clear the connection subscription"

                do! client.Close()
            finally
                finished.TrySetResult(Ok()) |> ignore
                stop.Cancel()

            let! _ = running.WaitAsync(TimeSpan.FromSeconds 5.)
            return ()
        })

let tests =
    testList
        "socket input/integration"
        [ testCaseTask
              "socket channel posts during snapshot handoff are delivered without holding the publication lock"
              (fun () -> subscriptionHandoff true)
          testCaseTask
              "in-process channel posts during snapshot handoff are delivered without holding the publication lock"
              (fun () -> subscriptionHandoff false)
          testCaseTask "bounded NDJSON reports correlated errors and accepts the next request" (fun () ->
              withBackend 2 (fun root _ path _ _ ->
                  task {
                      use stop = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
                      use! stream = connectSocket path stop.Token
                      let reader = BoundedLineReader(stream, ClientLimits.maxObjectUtf8Bytes)
                      let! _ = receive reader stop.Token
                      do! send stream "" stop.Token
                      let! invalid = post stream reader "bad" """{"kind":"sessions","id":"bad","unknown":true}"""
                      Expect.equal (kind invalid) "problem" "an invalid request receives a problem"

                      Expect.equal
                          (invalid.GetProperty("problem").GetProperty("code").GetString())
                          "invalid_request"
                          "invalid request code"

                      let text = String.replicate 1024 "界"

                      let packet =
                          JsonSerializer.Serialize
                              {| kind = "message"
                                 id = "unicode"
                                 session = "s"
                                 workdir = root
                                 context_only = true
                                 text = text |}

                      let! accepted = post stream reader "unicode" packet
                      Expect.equal (kind accepted) "accepted" "Unicode request is decoded as UTF-8"
                      do! send stream (String.replicate (ClientLimits.maxObjectUtf8Bytes + 1) "a") stop.Token

                      let mutable eof = false
                      let mutable refused = false

                      while not eof do
                          match! reader.Read stop.Token with
                          | None -> eof <- true
                          | Some line ->
                              let item = parseJson (ok line)

                              if kind item = "problem" then
                                  refused <- true

                      Expect.isTrue refused "overflow receives a problem before closure"
                  }))
          testCaseTask "a Session rename during connect follows the initial snapshot exactly once" (fun () ->
              withDirectory "socket-snapshot-" (fun directory ->
                  task {
                      use _claim = BackendDiscovery.claimSupervisor directory |> ok
                      use stop = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                      use transport = SocketInput.create directory 1 ignore
                      use store = Store.Open(Config.storeDirectory directory)
                      let configuration = ClientSettings.State(directory, Config.parse "{}" |> ok)

                      let settings: Settings =
                          { providerProfile = None
                            instructions = None
                            model = "fake"
                            effort = None
                            directory = directory
                            tools = Set.empty
                            mode = PermissionMode.Ask }

                      let session =
                          store.CreateSession(settings, None, Some "before", DateTimeOffset.UtcNow) |> ok

                      let id = BackendProjection.sessionText session.id

                      let services: Services =
                          { model = fun _ -> failtest "Rename never invokes the model."
                            toolSnapshot =
                              { tools = []
                                planTools = []
                                childTools = []
                                writableChildTools = [] }
                            stop = fun _ _ _ -> Task.FromResult(Ok())
                            liveTools = None
                            fileTracker = FileTracker()
                            notices = []
                            close = fun () -> Task.CompletedTask }

                      use service =
                          new AgentService(directory, configuration, store, transport, services, ignore)

                      let renaming =
                          TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously)

                      let server =
                          transport.Run(
                              { handlers transport.Instance (ClientHandlers.respond (AgentRequests.handle service)) with
                                  snapshots =
                                      fun () ->
                                          try
                                              use attempted = new ManualResetEventSlim()

                                              let competing =
                                                  Task.Run(fun () ->
                                                      attempted.Set()
                                                      transport.ReadPublication(fun () -> ()))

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
                                                          store.Session session.id |> Option.bind _.title = Some
                                                              "after"),
                                                      TimeSpan.FromSeconds 5.
                                                  ))
                                                  "Rename commits while connect holds the publication lock"

                                              renaming.SetResult rename
                                              AgentRequests.snapshots service transport.Mode ()
                                          with error ->
                                              renaming.TrySetException error |> ignore
                                              reraise () },
                              stop.Token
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
                                              return ClientProtocol.decode ClientLimits.maxObjectUtf8Bytes line |> ok
                                          }

                                      let! host = read ()
                                      Expect.equal host (greeting transport.Instance) "host greeting is first"

                                      let title () =
                                          task {
                                              match! read () with
                                              | Notification.Session snapshot when snapshot.session = id ->
                                                  return snapshot.title
                                              | notification ->
                                                  return failtestf "Expected Session snapshot, got %A" notification
                                          }

                                      let! initial = title ()
                                      let! notice = read ()

                                      Expect.equal
                                          notice
                                          (Notification.StartupNotice(
                                              transport.Instance,
                                              0,
                                              List.exactlyOne service.Notices
                                          ))
                                          "the startup notice belongs to the initial handshake"

                                      let! live = title ()

                                      Expect.equal
                                          initial
                                          (Some "before")
                                          "snapshot precedes the concurrent publication"

                                      Expect.equal live (Some "after") "the live Rename follows the snapshot"

                                      let marker = Notification.StartupNotice(transport.Instance, 1, "after Rename")
                                      transport.Publish marker
                                      let! next = read ()
                                      Expect.equal next marker "no stale or duplicate snapshots follow"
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
                      use transport = SocketInput.create directory 1 ignore
                      let initial = Notification.StartupNotice(transport.Instance, 0, "snapshot")
                      let live = Notification.StartupNotice(transport.Instance, 1, "live")
                      let handler = handlers transport.Instance (fun _ _ -> Task.FromResult live)

                      let server =
                          transport.Run(
                              { handler with
                                  snapshots = fun () -> [ greeting transport.Instance; initial ] },
                              stop.Token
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
                      use transport = SocketInput.create directory 2 ignore

                      let entered =
                          TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                      let handler =
                          handlers transport.Instance (fun request cancellation ->
                              task {
                                  match request with
                                  | Request.QuitAgent id ->
                                      stop.Cancel()
                                      return Notification.Quitting id
                                  | _ ->
                                      entered.SetResult()
                                      do! Task.Delay(Timeout.Infinite, cancellation)
                                      return failwith "the request should be cancelled"
                              })

                      let server = transport.Run(handler, stop.Token)

                      use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
                      use! stream = connectSocket (sharedSocketPath directory) deadline.Token
                      let reader = BoundedLineReader(stream, ClientLimits.maxObjectUtf8Bytes)
                      let! _ = receive reader deadline.Token
                      do! send stream """{"kind":"sessions","id":"pending"}""" deadline.Token
                      do! entered.Task.WaitAsync deadline.Token
                      do! send stream """{"kind":"quit_agent","id":"quit"}""" deadline.Token
                      let! a = receive reader deadline.Token
                      let! b = receive reader deadline.Token

                      let replies =
                          [ a; b ]
                          |> List.map (ClientProtocol.decode ClientLimits.maxObjectUtf8Bytes >> ok)

                      Expect.contains replies (Notification.Quitting "quit") "quit reply reaches its requester"

                      Expect.isTrue
                          (replies
                           |> List.exists (function
                               | Notification.Problem problem ->
                                   problem.id = Some "pending" && problem.code = ProblemCode.Unavailable
                               | _ -> false))
                          "host shutdown answers the interrupted request"

                      let! eof = reader.Read deadline.Token
                      Expect.isNone eof "replies precede EOF"
                      let! outcome = server
                      Expect.isOk outcome "host shutdown succeeds"
                  }))
          testCaseTask "a storage fault stops the listener and releases the socket" (fun () ->
              withDirectory "socket-storage-" (fun directory ->
                  task {
                      use _claim = BackendDiscovery.claimSupervisor directory |> ok
                      use stop = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
                      use transport = SocketInput.create directory 1 ignore
                      let fault = SqliteException("fixture storage failure", 10)
                      let mutable failure = None

                      let handler =
                          handlers transport.Instance (fun _ _ -> Task.FromException<Notification>(fault))

                      let server =
                          transport.Run(
                              { handler with
                                  failed = fun error -> failure <- Some error },
                              stop.Token
                          )

                      let path = sharedSocketPath directory
                      use! stream = connectSocket path stop.Token
                      let reader = BoundedLineReader(stream, ClientLimits.maxObjectUtf8Bytes)
                      let! reply = post stream reader "fault" """{"kind":"sessions","id":"fault"}"""
                      Expect.equal (kind reply) "problem" "a fault is correlated to the request"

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
                          JsonSerializer.Serialize
                              {| kind = "message"
                                 id = "first"
                                 session = "main"
                                 workdir = root
                                 text = "saved context"
                                 context_only = true |}

                      let! added = post stream reader "first" message
                      Expect.equal (kind added) "accepted" "the host admits the Session"
                      let session = added.GetProperty("session").GetString() |> nonNull
                      let! reply = post stream reader "quit" """{"kind":"quit_agent","id":"quit"}"""
                      Expect.equal (kind reply) "quitting" "the host acknowledges shutdown"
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
                                                  """{"kind":"sessions","id":"still-live"}"""

                                          Expect.equal (kind reply) "sessions" "the original writer stays connected"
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
                                              | Request.ReadHistory(_, { view = HistoryReadView.Conversation query }) ->
                                                  queries.Add query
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
                                              (JsonSerializer.Serialize(
                                                  if id = "first" then
                                                      {| kind = "message"
                                                         id = id
                                                         session = "main"
                                                         workdir = root
                                                         text = text |}
                                                      |> HostJson.serializeToNode
                                                  else
                                                      // Context-only input accumulates without starting steps,
                                                      // so history grows by pages while the client is away.
                                                      {| kind = "message"
                                                         id = id
                                                         session = "main"
                                                         text = text
                                                         context_only = true |}
                                                      |> HostJson.serializeToNode
                                              ))


                                      Expect.equal
                                          (kind receipt)
                                          "accepted"
                                          ("writer admission succeeds: " + receipt.GetRawText())

                                      return receipt.GetProperty("sequence").GetInt64()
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
                                                  | Notification.Subscribed("sub", Some _) -> subscribed <- true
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
                                                          (item.kind = ItemKind.User || item.kind = ItemKind.Context)
                                                          && item.text = "gap message " + string index)
                                                      |> List.length

                                                  Expect.equal count 1 "each missing message appears once"

                                              return ()
                                          })
                                      (fun () -> task { return! connection.Close() }))
                          })

              }

          testCaseTask "a background host exits after its idle period and stays while a client is attached"
          <| fun () ->
              withDirectory "galatea-idle-" (fun root ->
                  task {
                      let directory = Path.Combine(root, "data")
                      AgentDirectory.initialize directory
                      use stop = new CancellationTokenSource(TimeSpan.FromSeconds 30.)
                      let idle = TimeSpan.FromMilliseconds 600.
                      let mutable advancing = false
                      let mutable ticks = 0L

                      let sampled =
                          TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                      let clock =
                          { new TimeProvider() with
                              override _.TimestampFrequency = TimeSpan.TicksPerSecond

                              override _.GetTimestamp() =
                                  if Volatile.Read(&advancing) then
                                      let now = Interlocked.Add(&ticks, idle.Ticks)
                                      sampled.TrySetResult() |> ignore
                                      now
                                  else
                                      0L }

                      let server =
                          AgentBackend.startWithClock
                              clock
                              Fixtures.services
                              directory
                              (Some idle)
                              ignore
                              ignore
                              stop.Token

                      do!
                          withAsyncCleanup
                              (fun () ->
                                  task {
                                      let! _ = ready directory server
                                      let! attached = SocketClientConnection.AttachRunning(directory, stop.Token)
                                      let connection = attached |> Result.defaultWith failtest

                                      do!
                                          withAsyncCleanup
                                              (fun () ->
                                                  task {
                                                      Volatile.Write(&advancing, true)
                                                      do! sampled.Task.WaitAsync stop.Token
                                                      let request = Request.HostStatus "still-attached"
                                                      let! sent = connection.Send(request, stop.Token)
                                                      sent |> ok
                                                      let mutable answered = false

                                                      while not answered do
                                                          let! received = connection.Read stop.Token

                                                          let packet =
                                                              received
                                                              |> Option.defaultWith (fun () ->
                                                                  failtest "attached host stopped")
                                                              |> ok

                                                          answered <- Response.matches request packet
                                                  })
                                              (fun () -> task { do! connection.Close() })

                                      let! outcome = server.WaitAsync(TimeSpan.FromSeconds 10.)
                                      Expect.equal outcome (Ok()) "idle exit is an ordinary shutdown"
                                      Expect.isFalse (Fixtures.hasSharedHost directory) "idle exit unlinks the socket"
                                  })
                              (fun () ->
                                  task {
                                      stop.Cancel()
                                      let! _ = server.WaitAsync(TimeSpan.FromSeconds 10.)
                                      return ()
                                  })
                  }) ]
