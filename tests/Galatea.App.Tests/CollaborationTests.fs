module Galatea.App.CollaborationTests

open System
open System.Collections.Concurrent
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open Microsoft.Data.Sqlite
open Galatea.Agent
open Galatea.App.Backend
open Galatea.App.Common
open Galatea.App.Fixtures
open Galatea.App.Tools
open Galatea.App.Transport
open Galatea.Protocol
open Galatea.TestSupport

let private profile name body : Profile =
    { name = name
      display_name = Some "编辑 🧭"
      provider = None
      model = Some name
      reasoning_effort = None
      permission_mode = Some SessionPermissionMode.Ask
      tools = Some []
      raw_prompt = Some false
      system_prompt = body }

let private profileTests =
    testList
        "profiles/unit"
        [ testCase "YAML CRUD preserves exact Markdown and hot-reads external edits"
          <| fun () ->
              withDirectorySync "roles-" (fun root ->
                  let first =
                      { profile "editor" " \r\n# 编辑\n\n---\n" with
                          permission_mode = Some SessionPermissionMode.Plan }

                  Expect.equal (Profiles.list root |> ok) [] "initially empty"
                  Expect.equal (Profiles.save root first |> ok) first "saved"
                  Expect.equal (Profiles.get root first.name |> ok) first "Unicode metadata and body round-trip"
                  Expect.equal (Profiles.list root |> ok) [ "editor" ] "lists the safe filename"

                  let file = Path.Combine(root, "profiles", "editor.md")

                  if not (OperatingSystem.IsWindows()) then
                      Expect.equal
                          (File.GetUnixFileMode file)
                          (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                          "saved profile is private"

                  File.WriteAllText(file, "---\r\nname: editor\r\ntools: [read]\r\n---\r\nexternal\r\n")
                  let edited = Profiles.get root "editor" |> ok
                  Expect.equal edited.system_prompt "external\r\n" "do not normalize the prompt"
                  Expect.equal edited.tools (Some [ "read" ]) "hot-read tools"
                  Expect.isNone edited.raw_prompt "omitting raw mode leaves the default"
                  Expect.equal (Profiles.delete root "editor" |> ok) "editor" "deletes the template"
                  Expect.isError (Profiles.get root "editor") "template no longer exists")
          testCase "YAML refuses duplicate frontmatter keys with distinct values"
          <| fun () ->
              let raw =
                  "---\nname: editor\npermission_mode: ask\npermission_mode: bypass\n---\nbody"

              Expect.isError (Profiles.parse "editor" raw) "one permission mode per profile"

          testCase "YAML and filenames reject invalid input with no side effect"
          <| fun () ->
              withDirectorySync "bad-roles-" (fun root ->
                  for name in
                      [ "../editor"
                        "/tmp/editor"
                        "a.b"
                        "a b"
                        "all"
                        "Editor"
                        "editor\n"
                        "a\\b"
                        String('a', 65) ] do
                      Expect.isError (Profiles.get root name) "unsafe get"
                      Expect.isError (Profiles.save root (profile name "body")) "unsafe save"
                      Expect.isError (Profiles.delete root name) "unsafe delete"

                  for raw in
                      [ "no frontmatter"
                        "---\nname: other\n---\n"
                        "---\nname: editor\nname: editor\n---\n"
                        "---\nname: editor\npermission_mode: unknown\n---\n"
                        "---\nname: editor\ntools: read\n---\n"
                        "---\nname: editor\ntools: [read, read]\n---\n"
                        "---\nname: editor\nraw_prompt: yes\n---\n"
                        "---\nname: editor\nsystem_prompt: inline\n---\n"
                        "---\nname: editor\n---\n" + String('x', 65_537) ] do
                      Expect.isError (Profiles.parse "editor" raw) "refuses malformed frontmatter"

                  let folder = Directory.CreateDirectory(Path.Combine(root, "profiles")).FullName
                  let outside = Path.Combine(root, "elsewhere.md")
                  File.WriteAllText(outside, "---\nname: editor\n---\noutside")
                  let linked = Path.Combine(folder, "editor.md")
                  File.CreateSymbolicLink(linked, outside) |> ignore
                  Expect.isError (Profiles.get root "editor") "rejects symlink read"
                  Expect.isError (Profiles.save root (profile "editor" "replacement")) "rejects symlink write"
                  Expect.isError (Profiles.delete root "editor") "rejects deleting a symlink"
                  Expect.equal (Profiles.list root |> ok) [] "excludes links"
                  File.Delete linked
                  Directory.Delete folder
                  Directory.CreateSymbolicLink(folder, root) |> ignore
                  Expect.isError (Profiles.list root) "rejects linked profile directory")
          testCase "composes only offered tool contracts and supports a byte-exact bare prompt"
          <| fun () ->
              withDirectorySync "role-instructions-" (fun root ->
                  let work = Directory.CreateDirectory(Path.Combine(root, "work")).FullName
                  File.WriteAllText(Path.Combine(root, "AGENTS.md"), "global guidance")
                  File.WriteAllText(Path.Combine(work, "AGENTS.md"), "workspace guidance")
                  let memory = AgentInstructions.memoryPath root work
                  Directory.CreateDirectory(Path.GetDirectoryName memory |> nonNull) |> ignore
                  File.WriteAllText(memory, "project memory")

                  let role =
                      Some
                          { name = Some "editor"
                            rawPrompt = false }

                  let text = "Speak candidly. \r\n"
                  let styled = AgentInstructions.build root work (set [ "read" ]) role (Some text)
                  Expect.stringStarts styled text "custom role replaces the persona"
                  Expect.stringContains styled "Use read to inspect" "read contract"
                  Expect.isFalse (styled.Contains "You are Galatea") "default persona is replaced"
                  Expect.isFalse (styled.Contains "Use shell") "shell contract excluded"
                  Expect.isFalse (styled.Contains "Use edit") "edit contract excluded"
                  Expect.isFalse (styled.Contains "Use write") "write contract excluded"
                  Expect.stringContains styled "project memory" "normal memory load"
                  Expect.stringContains styled "workspace guidance" "normal workspace load"

                  let raw =
                      AgentInstructions.build
                          root
                          work
                          (set [ "read"; "shell" ])
                          (Some { name = None; rawPrompt = true })
                          (Some text)

                  Expect.equal raw text "bare prompt skips all other text"
                  let ordinary = AgentInstructions.build root work Set.empty None (Some text)
                  Expect.stringStarts ordinary "You are Galatea" "legacy default persona"
                  Expect.stringContains ordinary ("Session instructions:\n" + text) "legacy additive instructions"

                  let unnamed = Some { name = None; rawPrompt = false }

                  Expect.equal
                      (AgentInstructions.build root work Set.empty unnamed (Some text))
                      ordinary
                      "a stored unnamed non-raw binding keeps the default persona") ]

let private factory tools responder : ServiceFactory =
    fun _ _ _ ->
        Task.FromResult(
            Ok
                { model = fun _ _ -> { stream = responder }
                  availableModels = fun _ _ -> Task.FromResult(Ok [])
                  toolSnapshot =
                    { tools = tools
                      planTools = []
                      childTools = []
                      writableChildTools = [] }
                  stop = fun _ _ _ -> Task.FromResult(Ok())
                  liveTools = None
                  fileTracker = FileTracker()
                  notices = []
                  close = fun () -> Task.CompletedTask }
        )

let private withProfileServiceUsing configure body =
    withDirectorySync "profile-service-" (fun root ->
        let config = Config.parse "{}" |> ok
        File.WriteAllText(Path.Combine(root, "config.json"), "{}")
        use store = Store.Open(Config.storeDirectory root)
        use transport = InProcessTransport.create (fun _ _ _ -> Task.FromResult(Ok()))
        let configuration = ClientSettings.State(root, config)

        let services =
            factory
                []
                (fun _ _ _ -> failtest "These requests do not run the model.")
                root
                configuration
                CancellationToken.None
            |> fun created -> created.GetAwaiter().GetResult() |> ok

        use service =
            AgentService.Open(root, configuration, store, transport, configure services, raise)

        body service transport)

let private withProfileService body = withProfileServiceUsing id body

let private profileServiceTests =
    testList
        "profile service/unit"
        [ testCase "fork holds exclusive Session access before creating its destination"
          <| fun () ->
              withProfileService (fun service _ ->
                  let settings: Settings =
                      { providerProfile = None
                        instructions = None
                        model = ""
                        effort = None
                        directory = service.Directory
                        tools = Set.empty
                        mode = PermissionMode.Ask }

                  let source = service.Host.CreateSession(settings) |> ok

                  service.Store.Append(
                      source.id,
                      MessageBody.Input(Source.User, [ Part.Text "kept" ]),
                      DateTimeOffset.UtcNow
                  )
                  |> ignore

                  use entered = new ManualResetEventSlim()
                  use release = new ManualResetEventSlim()

                  let reader =
                      Task.Run(fun () ->
                          service.ChangeSession(fun () ->
                              entered.Set()
                              release.Wait(TimeSpan.FromSeconds 5.) |> ignore))

                  Expect.isTrue (entered.Wait(TimeSpan.FromSeconds 5.)) "a message admission holds shared access"

                  let pending =
                      AgentRequests.handle
                          service
                          (Request.Control(
                              "fork",
                              ControlRequest.Fork(BackendProjection.sessionText source.id, "exclusive-fork", None)
                          ))
                          CancellationToken.None

                  try
                      Expect.isFalse
                          (pending.Wait(TimeSpan.FromMilliseconds 200.))
                          "fork waits for shared admissions to leave"

                      Expect.isNone
                          (service.Store.Session(Selectors.session "exclusive-fork"))
                          "no destination is exposed while fork waits"
                  finally
                      release.Set()
                      reader.GetAwaiter().GetResult()

                  Expect.isOk (pending.GetAwaiter().GetResult()) "fork completes after the admission releases"

                  Expect.equal
                      (service.Store.Path(Selectors.session "exclusive-fork") |> List.map _.body)
                      (service.Store.Path source.id |> List.map _.body)
                      "the completed destination has its entire history")

          testCase "forking a child inherits its root profile and raw prompt mode"
          <| fun () ->
              withProfileService (fun service _ ->
                  let settings: Settings =
                      { providerProfile = None
                        instructions = Some "literal prompt"
                        model = ""
                        effort = None
                        directory = service.Directory
                        tools = Set.empty
                        mode = PermissionMode.Ask }

                  let binding =
                      { name = Some "reviewer"
                        rawPrompt = true }

                  let create, _ =
                      service.PrepareRootSession(
                          settings,
                          Some binding,
                          SessionId "profile-root",
                          "profile-root",
                          None,
                          (fun _ -> failtest "fresh root")
                      )

                  let root = create () |> ok

                  let child =
                      service.Store.CreateSession(settings, Some root.id, None, DateTimeOffset.UtcNow)
                      |> ok

                  service.Store.Append(
                      child.id,
                      MessageBody.Input(Source.User, [ Part.Text "kept" ]),
                      DateTimeOffset.UtcNow
                  )
                  |> ignore

                  Expect.isNone (service.SessionProfile child.id) "child has no separate profile record"

                  let result =
                      AgentRequests.handle
                          service
                          (Request.Control(
                              "fork-child",
                              ControlRequest.Fork(BackendProjection.sessionText child.id, "child-fork", None)
                          ))
                          CancellationToken.None
                      |> fun work -> work.GetAwaiter().GetResult()

                  Expect.isOk result "child fork succeeds"
                  let fork = service.Store.Session(Selectors.session "child-fork") |> Option.get

                  Expect.equal
                      (service.SessionProfile fork.id)
                      (Some binding)
                      "fork keeps the effective root profile and raw mode"

                  Expect.equal fork.settings.instructions settings.instructions "fork keeps the inherited prompt")

          testCase "fork failures roll back copied files and history before publishing"
          <| fun () ->
              for fault in [ "copy"; "append" ] do
                  withProfileService (fun service _ ->
                      let settings: Settings =
                          { providerProfile = None
                            instructions = None
                            model = ""
                            effort = None
                            directory = service.Directory
                            tools = Set.empty
                            mode = PermissionMode.Ask }

                      let source = service.Host.CreateSession(settings) |> ok

                      service.Store.Append(
                          source.id,
                          MessageBody.Input(Source.User, [ Part.Text "kept" ]),
                          DateTimeOffset.UtcNow
                      )
                      |> ignore

                      service.PublishSession source.id
                      let target = Selectors.session "forked"

                      let files =
                          Directory
                              .CreateDirectory(Path.Combine(service.Store.SessionDirectory source.id, "files"))
                              .FullName

                      File.WriteAllText(Path.Combine(files, "kept"), "copied")

                      use connection =
                          new SqliteConnection(
                              "Data Source="
                              + Path.Combine(service.Store.Directory, "agent.sqlite")
                              + ";Pooling=False"
                          )

                      connection.Open()
                      use command = connection.CreateCommand()

                      if fault = "copy" then
                          File.CreateSymbolicLink(
                              Path.Combine(files, "broken"),
                              Path.Combine(service.Directory, "missing")
                          )
                          |> ignore
                      else
                          let (SessionId id) = target

                          command.CommandText <-
                              $"CREATE TRIGGER refuse_fork BEFORE INSERT ON messages WHEN NEW.session_id = '{id}' BEGIN SELECT RAISE(ABORT, 'refuse copied message'); END;"

                          command.ExecuteNonQuery() |> ignore

                      let fork () =
                          AgentRequests.handle
                              service
                              (Request.Control(
                                  "fork",
                                  ControlRequest.Fork(BackendProjection.sessionText source.id, "forked", None)
                              ))
                              CancellationToken.None
                          |> fun work -> work.GetAwaiter().GetResult()

                      if fault = "copy" then
                          Expect.throwsT<FileNotFoundException> (fun () -> fork () |> ignore) "copy fails"
                      else
                          Expect.throwsT<SqliteException> (fun () -> fork () |> ignore) "history commit fails"

                      Expect.isNone (service.Store.Session target) "no orphan Session"
                      Expect.isFalse (Directory.Exists(service.Store.SessionDirectory target)) "no orphan files"

                      Expect.isFalse
                          (service.OpenSessionSnapshots()
                           |> List.exists (function
                               | Notification.Session snapshot ->
                                   snapshot.session = BackendProjection.sessionText target
                               | _ -> false))
                          "no orphan publication"

                      if fault = "copy" then
                          File.Delete(Path.Combine(files, "broken"))
                      else
                          command.CommandText <- "DROP TRIGGER refuse_fork;"
                          command.ExecuteNonQuery() |> ignore

                      Expect.isOk (fork ()) "retry reuses the selector"

                      Expect.equal
                          (service.Store.Path target |> List.map _.body)
                          (service.Store.Path source.id |> List.map _.body)
                          "history copied before publication"

                      Expect.equal
                          (File.ReadAllText(Path.Combine(service.Store.SessionDirectory target, "files", "kept")))
                          "copied"
                          "files copied")

          testCaseTask "service shutdown retains channel and session locks until slow workers finish"
          <| fun () ->
              withDirectory "service-drain-" (fun root ->
                  task {
                      let config = Config.parse "{}" |> ok
                      File.WriteAllText(Path.Combine(root, "config.json"), "{}")
                      use store = Store.Open(Config.storeDirectory root)
                      use transport = InProcessTransport.create (fun _ _ _ -> Task.FromResult(Ok()))
                      let configuration = ClientSettings.State(root, config)

                      let entered =
                          TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                      let canceled =
                          TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                      let release =
                          TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                      let mutable owner: AgentService option = None
                      let mutable checkedResources = false

                      let tool: ToolAdapter =
                          { spec =
                              { name = "slow"
                                description = "fixture"
                                schema = "{}" }
                            source = ToolSource.Local "fixture"
                            kind = ToolKind.Read
                            inlineWait = fun _ -> TimeSpan.Zero
                            target = fun _ _ -> Ok(Target.Path root)
                            run =
                              fun context _ token ->
                                  task {
                                      use _registration = token.Register(fun () -> canceled.TrySetResult() |> ignore)
                                      entered.SetResult()
                                      do! release.Task
                                      let service = owner.Value
                                      service.SessionProfile context.session |> ignore
                                      service.ChangeSession(ignore) |> ignore
                                      checkedResources <- true
                                      return Outcome.Returned []
                                  } }

                      let mutable requests = 0

                      let responder (_: ModelRequest) _ _ =
                          let calls =
                              if Interlocked.Increment(&requests) = 1 then
                                  [ { id = "slow"
                                      name = "slow"
                                      arguments = "{}" } ]
                              else
                                  []

                          Task.FromResult(
                              Ok
                                  { model = ""
                                    parts = [ Part.Text "fixture" ]
                                    calls = calls
                                    reasoning = None
                                    native = None
                                    usage = Usage.zero
                                    stop =
                                      if calls.IsEmpty then
                                          StopReason.Natural
                                      else
                                          StopReason.ToolUse }
                          )

                      let! services = factory [ tool ] responder root configuration CancellationToken.None

                      let service =
                          AgentService.Open(root, configuration, store, transport, services |> ok, raise)

                      owner <- Some service

                      let settings: Settings =
                          { providerProfile = None
                            instructions = None
                            model = ""
                            effort = None
                            directory = root
                            tools = Set.singleton "slow"
                            mode = PermissionMode.Ask }

                      let session = service.Host.CreateSession(settings) |> ok
                      service.Host.Send(session.id, [ Part.Text "start" ]) |> ok |> ignore
                      do! entered.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                      let closing = (service :> IAsyncDisposable).DisposeAsync().AsTask()

                      try
                          do! canceled.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                          let! early = Task.WhenAny(closing, Task.Delay(TimeSpan.FromSeconds 5.2))

                          Expect.isFalse
                              (obj.ReferenceEquals(early, closing))
                              "the bounded Host wait cannot dispose worker dependencies"
                      finally
                          release.TrySetResult() |> ignore

                      do! closing.WaitAsync(TimeSpan.FromSeconds 5.)
                      Expect.isTrue checkedResources "the late worker used live channel storage and session locks"
                  })

          testCase "settings requests after service shutdown return a clean refusal"
          <| fun () ->
              withProfileService (fun service _ ->
                  (service :> IDisposable).Dispose()

                  Expect.equal
                      (service.ReloadSettings(CancellationToken.None).GetAwaiter().GetResult())
                      (Error "The host is stopping.")
                      "reload refusal"

                  Expect.equal
                      (service.UpdateSettings("stale", [], CancellationToken.None).GetAwaiter().GetResult())
                      (Error "The host is stopping.")
                      "update refusal")

          testCase "committed settings refresh the shell after a canceled MCP reload"
          <| fun () ->
              for operation in [ "update"; "reload" ] do
                  use caller = new CancellationTokenSource()
                  let mutable refreshed = false

                  let configure (services: Services) =
                      let tools: ToolSet =
                          { snapshot =
                              fun () ->
                                  { tools = []
                                    planTools = []
                                    childTools = []
                                    writableChildTools = [] }
                            getNotices = fun () -> []
                            fileTracker = services.fileTracker
                            reload =
                              fun _ _ token ->
                                  caller.Cancel()
                                  Task.FromCanceled<Result<string list, string>>(token)
                            refreshShell =
                              fun _ token ->
                                  Expect.isFalse
                                      token.IsCancellationRequested
                                      "committed refresh does not inherit client cancellation"

                                  refreshed <- true
                                  Task.FromResult()
                            close = fun () -> Task.CompletedTask }

                      { services with liveTools = Some tools }

                  withProfileServiceUsing configure (fun service _ ->
                      let current = service.Configuration.Get None |> ok

                      let running =
                          if operation = "reload" then
                              service.ReloadSettings caller.Token
                          else
                              service.UpdateSettings(
                                  current.version,
                                  [ ConfigurationSection.Mcp(Some []) ],
                                  caller.Token
                              )

                      try
                          running.GetAwaiter().GetResult() |> ignore
                          failtest "caller cancellation is preserved"
                      with :? OperationCanceledException ->
                          ()

                      Expect.isTrue refreshed "the shell catalog is synchronized after commit")

          testCase "profile CRUD progresses while another thread owns the publication gate"
          <| fun () ->
              withProfileService (fun service transport ->
                  let role = profile "editor" "Review changes."

                  let replies =
                      transport.ReadPublication(fun () ->
                          let request =
                              Task.Run(fun () ->
                                  [ ProfileRequest.Save role
                                    ProfileRequest.List
                                    ProfileRequest.Get role.name
                                    ProfileRequest.Delete role.name
                                    ProfileRequest.List ]
                                  |> List.map (service.ProfileRequest >> ok))

                          Expect.isTrue
                              (request.Wait(TimeSpan.FromSeconds 3.))
                              "profile requests do not wait for publication"

                          request.Result)

                  Expect.equal
                      replies
                      [ ProfileReply.Saved role
                        ProfileReply.Listed [ role.name ]
                        ProfileReply.Found role
                        ProfileReply.Deleted role.name
                        ProfileReply.Listed [] ]
                      "profile CRUD preserves the existing replies") ]

let private inlineSpec handle =
    { handle = handle
      role_prompt = Some("Play " + handle + ".")
      profile = None
      chat_only = true
      workdir = None
      provider = None
      model = None
      reasoning_effort = None }

let private requestId () = Guid.NewGuid().ToString("N")

let private roomRequest (service: AgentService) id operation =
    task {
        match! AgentRequests.handle service (Request.Room(id, operation)) CancellationToken.None with
        | Ok(Notification.Room(_, reply)) -> return Ok reply
        | Ok(Notification.Problem problem) -> return Error problem.text
        | Ok other -> return failtestf "Unexpected notification %A" other
        | Error problem -> return Error problem
    }

let private ask service operation =
    task {
        let! reply = roomRequest service (requestId ()) operation
        return ok reply
    }

let private created =
    function
    | RoomReply.Saved snapshot -> snapshot
    | other -> failtestf "Expected Saved, got %A" other

let private found =
    function
    | RoomReply.Subscribed(Some snapshot) -> snapshot
    | other -> failtestf "Expected Subscribed, got %A" other

let private posted =
    function
    | RoomReply.Posted post -> post
    | other -> failtestf "Expected Posted, got %A" other

let private history =
    function
    | RoomReply.History page -> page.messages
    | other -> failtestf "Expected History, got %A" other

let private settings root =
    { providerProfile = None
      instructions = None
      model = ""
      effort = None
      directory = root
      tools = Set.empty
      mode = PermissionMode.Ask }

let private sessionSpec (session: Session) handle =
    RoomMemberSpec.ExistingSession(BackendProjection.sessionText session.id, Some handle)

let private input (request: ModelRequest) =
    request.messages
    |> List.rev
    |> List.tryPick (fun message ->
        match message.body with
        | MessageBody.Input(_, parts) -> Some(BackendProjection.textOf parts)
        | _ -> None)
    |> Option.defaultValue ""

let private reply (request: ModelRequest) text =
    Ok
        { model = request.settings.model
          parts = [ Part.Text text ]
          calls = []
          reasoning = None
          native = None
          usage = Usage.zero
          stop = StopReason.Natural }

let private callTool request call =
    reply request ""
    |> Result.map (fun turn ->
        { turn with
            parts = []
            calls = [ call ]
            stop = StopReason.ToolUse })

let private withServiceUsing configText (store: Store) root responder body =
    task {
        let config = Config.parse configText |> ok
        File.WriteAllText(Path.Combine(root, "config.json"), configText)
        let configuration = ClientSettings.State(root, config)
        use transport = InProcessTransport.create (fun _ _ _ -> Task.FromResult(Ok()))
        let! services = factory [] responder root configuration CancellationToken.None

        use service =
            AgentService.Open(root, configuration, store, transport, ok services, raise)

        return! body service
    }

let private withService store root responder body =
    withServiceUsing "{}" store root responder body

let private drain (service: AgentService) =
    eventually 5. "Host and routing both drain" (fun () -> service.TrySealIfDrained(fun () -> true))

let private expectWirePage reply =
    let notification = Notification.Room("page", reply)
    let line = NotificationLine.encode notification

    Expect.isLessThanOrEqual
        (Encoding.UTF8.GetByteCount line)
        ClientLimits.maxReplyUtf8Bytes
        "the entire reply fits the byte budget"

    Expect.isTrue
        (ClientProtocol.decode ClientLimits.maxObjectUtf8Bytes line = Ok notification)
        "the transport returns the page itself"

let private wireTests =
    testList
        "room wire/unit"
        [ testCase "room requests and new notifications round-trip"
          <| fun () ->
              let member_ = RoomMemberSpec.InlineAgent(inlineSpec "writer")

              let operations =
                  [ RoomRequest.List
                    RoomRequest.Create(
                        "Round table",
                        RoomMode.Banter,
                        [ member_; RoomMemberSpec.ExistingSession("root", None) ]
                    )
                    RoomRequest.Edit(
                        "room",
                        { title = Some "Draft"
                          mode = None
                          archived = None
                          additions = []
                          members = [] }
                    )
                    RoomRequest.Delete "room"
                    RoomRequest.Post("room", "@writer", DeliveryIntent.NoteOnly)
                    RoomRequest.Post("room", "hello", DeliveryIntent.Auto)
                    RoomRequest.Continue "room"
                    RoomRequest.History("room", Some 42L)
                    RoomRequest.Subscribe None ]

              for operation in operations do
                  let request = Request.Room("req", operation)
                  let encoded = ClientProtocol.encode request
                  Expect.equal (Protocol.decode ClientLimits.maxObjectUtf8Bytes encoded) (Ok request) "room request"

              for notification in
                  [ Notification.RoomDeleted "room"
                    Notification.RoomDelta("room", "root", "writer", "chunk") ] do
                  Expect.equal
                      (Protocol.encode notification
                       |> ClientProtocol.decode ClientLimits.maxObjectUtf8Bytes)
                      (Ok notification)
                      "room notification"

          testCase "room member wire snapshots omit storage and inactive turn fields"
          <| fun () ->
              use document =
                  System.Text.Json.JsonDocument.Parse(
                      """{"member_id":"member","session_id":"root","handle":"reviewer","chat_only":false,"muted":false,"pending_wakes":0}"""
                  )

              let member_ = HostJson.decode<RoomMember> document.RootElement |> ok
              Expect.isNone member_.turn_active "stored members never imply room turn ownership"
              Expect.isNone member_.question "stored members never imply a pending question"

              use encoded = System.Text.Json.JsonDocument.Parse(HostJson.serialize member_)
              let fields = encoded.RootElement.EnumerateObject() |> Seq.map _.Name |> Set.ofSeq
              Expect.isFalse (fields.Contains "last_seen_seq") "delivery watermark stays internal"
              Expect.isFalse (fields.Contains "joined_at") "join timestamp stays internal"

          testCase "strict decoding rejects obsolete operations, fields and invalid inline specs"
          <| fun () ->
              let decode = Protocol.decode ClientLimits.maxObjectUtf8Bytes

              for raw in
                  [ """{"kind":"channel","id":"x","operation":"list"}"""
                    """{"kind":"room","id":"x","operation":"create","title":"A","mode":"dm","members":[]}"""
                    """{"kind":"room","id":"x","operation":"create","title":"A","mode":"mention","members":[],"ttl_budget":6}"""
                    """{"kind":"room","id":"x","operation":"create","title":"A","mode":"mention","members":[{"kind":"human","handle":"user"}]}"""
                    """{"kind":"room","id":"x","operation":"post","room_id":"r","handle":"user","content":"hi","delivery":{"kind":"note_only"}}"""
                    """{"kind":"room","id":"x","operation":"post","room_id":"r","content":"hi","mentions":[],"delivery":{"kind":"note_only"}}"""
                    """{"kind":"room","id":"x","operation":"post","room_id":"r","content":"hi","delivery":{"kind":"wake","member_ids":["same","same"]}}"""
                    """{"kind":"room","id":"x","operation":"post","room_id":"r","content":"hi","delivery":{"kind":"wake","member_ids":[]}}"""
                    """{"kind":"room","id":"x","operation":"trigger","room_id":"r","handle":"writer"}"""
                    """{"kind":"room","id":"x","operation":"create","title":"A","mode":"banter","members":[{"kind":"inline_agent","spec":{"handle":"all","chat_only":true,"role_prompt":"hey"}}]}"""
                    """{"kind":"room","id":"x","operation":"create","title":"A","mode":"banter","members":[{"kind":"inline_agent","spec":{"handle":"a","chat_only":true}}]}"""
                    """{"kind":"room","id":"x","operation":"create","title":"A","mode":"banter","members":[{"kind":"inline_agent","spec":{"handle":"a","chat_only":false,"role_prompt":"hey"}}]}"""
                    """{"kind":"room","id":"x","operation":"create","title":"A","mode":"banter","members":[{"kind":"inline_agent","spec":{"handle":"a","chat_only":false,"workdir":"workspace","role_prompt":"hey"}}]}"""
                    """{"kind":"room","id":"x","operation":"update","room_id":"r","expected_revision":0}"""
                    """{"kind":"room","id":"x","operation":"update","room_id":"r","expected_revision":0,"title":null,"mode":null,"archived":null}"""
                    """{"kind":"room","id":"x","operation":"delete","room_id":"r","expected_revision":-1}"""
                    """{"kind":"room","id":"x","operation":"delete","room_id":"r","expected_revision":9223372036854775808}"""
                    """{"kind":"room","id":"x","operation":"list","page_size":16}"""
                    """{"kind":"room","id":"x","operation":"post","room_id":"r","content":"post","delivery":"wake"}"""
                    """{"kind":"room","id":"x","operation":"history","room_id":"r","after":-1}"""
                    """{"kind":"room","id":"x","operation":"history","room_id":"r","after":9223372036854775808}""" ] do
                  Expect.isError (decode raw) raw

              let create =
                  Request.Room(
                      "x",
                      RoomRequest.Create(
                          "Coding",
                          RoomMode.Mention,
                          [ RoomMemberSpec.InlineAgent
                                { inlineSpec "writer" with
                                    chat_only = false
                                    workdir = Some(Path.Combine(Path.GetTempPath(), requestId ())) } ]
                      )
                  )

              Expect.equal (decode (ClientProtocol.encode create)) (Ok create) "existence is checked by the backend"

              let invalidNotice =
                  """{"kind":"room_message","room_id":"r","handle":"x","message":{"room_id":"r","seq":1,"id":"m","sender_kind":"human","handle":"x","content":"hi","created_at":0}}"""

              Expect.isError (ClientProtocol.decode ClientLimits.maxObjectUtf8Bytes invalidNotice) "old actor" ]

let private exec (connection: SqliteConnection) sql =
    use command = connection.CreateCommand()
    command.CommandText <- sql
    command.ExecuteNonQuery() |> ignore

let private scalar (connection: SqliteConnection) sql =
    use command = connection.CreateCommand()
    command.CommandText <- sql
    command.ExecuteScalar()

let private legacy root version =
    use connection =
        ChannelDatabase.connect SqliteOpenMode.ReadWriteCreate (ChannelDatabase.path root)

    connection.Open()

    exec
        connection
        $"""CREATE TABLE channels(id TEXT PRIMARY KEY, title TEXT);
             CREATE TABLE channel_members(channel_id TEXT, actor_id TEXT);
             CREATE TABLE channel_messages(channel_id TEXT, content TEXT);
             CREATE TABLE session_profiles(session_id TEXT PRIMARY KEY, profile TEXT, raw_prompt INTEGER NOT NULL);
             INSERT INTO channels VALUES('old', 'Old room');
             INSERT INTO channel_members VALUES('old', 'existing');
             INSERT INTO channel_messages VALUES('old', 'old body');
             INSERT INTO session_profiles VALUES('existing', 'editor', 1), ('unnamed', NULL, 0);
             PRAGMA user_version = %d{version};"""

let private migrations =
    testList
        "room schema/unit"
        [ for version in [ 1; 2 ] do
              testCase $"v%d{version} resets legacy channels and preserves profiles verbatim"
              <| fun () ->
                  withDirectorySync "room-upgrade-" (fun root ->
                      legacy root version

                      let profileSql () =
                          use database =
                              ChannelDatabase.connect SqliteOpenMode.ReadOnly (ChannelDatabase.path root)

                          database.Open()
                          scalar database "SELECT sql FROM sqlite_schema WHERE name = 'session_profiles';"

                      let expectedSql = profileSql ()
                      use rooms = ChannelStore.Open root
                      Expect.isEmpty (rooms.List()) "v3 starts without old rooms"

                      Expect.equal
                          (rooms.Profile "existing")
                          (Some
                              { name = Some "editor"
                                rawPrompt = true })
                          "named binding"

                      Expect.equal
                          (rooms.Profile "unnamed")
                          (Some { name = None; rawPrompt = false })
                          "unnamed binding"

                      Expect.equal (profileSql ()) expectedSql "profile table SQL is identical"
                      Expect.isEmpty (Directory.GetFiles(root, "*.backup*.sqlite")) "startup does not make an archive"

                      use live =
                          ChannelDatabase.connect SqliteOpenMode.ReadOnly (ChannelDatabase.path root)

                      live.Open()
                      Expect.equal (scalar live "PRAGMA user_version;") (box 3L) "v3 is active"

                      Expect.equal
                          (scalar
                              live
                              "SELECT count(*) FROM sqlite_schema WHERE name IN ('channels','channel_messages','channel_members');")
                          (box 0L)
                          "legacy tables were removed")

          testCase "a future channel schema is rejected without modifying its version or tables"
          <| fun () ->
              withDirectorySync "room-future-schema-" (fun root ->
                  legacy root 4

                  use database =
                      ChannelDatabase.connect SqliteOpenMode.ReadWrite (ChannelDatabase.path root)

                  database.Open()
                  exec database "INSERT INTO channels VALUES ('future', 'future data');"

                  let failure =
                      try
                          use _rooms = ChannelStore.Open root
                          failtest "a future schema must be refused"
                      with :? InvalidDataException as error ->
                          error.Message

                  Expect.stringContains failure "schema version 4" "the refusal names the version"
                  Expect.equal (scalar database "PRAGMA user_version;") (box 4L) "version preserved"

                  Expect.equal
                      (scalar database "SELECT title FROM channels WHERE id = 'future';")
                      (box "future data")
                      "existing table data preserved"

                  Expect.equal
                      (scalar database "SELECT count(*) FROM sqlite_schema WHERE name = 'rooms';")
                      (box 0L)
                      "no migration DDL ran")

          testCase "backup and restore preserve room data and profiles still in the WAL"
          <| fun () ->
              withDirectorySync "room-backup-wal-" (fun root ->
                  let directory = Config.storeDirectory root

                  do
                      use _store = Store.Open directory
                      ()

                  use rooms = ChannelStore.Open directory

                  use writer =
                      ChannelDatabase.connect SqliteOpenMode.ReadWrite (ChannelDatabase.path directory)

                  writer.Open()
                  exec writer "PRAGMA wal_autocheckpoint = 0; PRAGMA wal_checkpoint(TRUNCATE);"

                  let binding =
                      { name = Some "editor"
                        rawPrompt = true }

                  rooms.BindProfile("existing", binding)
                  rooms.Create("room", "Saved", RoomMode.Mention, [], []) |> ok |> ignore

                  let bare = Path.Combine(root, "without-wal.sqlite")
                  File.Copy(ChannelDatabase.path directory, bare)
                  use mainOnly = ChannelDatabase.connect SqliteOpenMode.ReadOnly bare
                  mainOnly.Open()
                  Expect.equal (scalar mainOnly "SELECT count(*) FROM rooms;") (box 0L) "room is still in WAL"

                  Expect.equal
                      (scalar mainOnly "SELECT count(*) FROM session_profiles;")
                      (box 0L)
                      "profile is still in WAL"

                  let archive = Path.Combine(root, "backup")
                  let restored = Path.Combine(root, "restored")
                  Maintenance.backup root archive |> ok
                  Maintenance.restore restored archive |> ok

                  for location in [ archive; Config.storeDirectory restored ] do
                      use copied = ChannelStore.Open location
                      Expect.equal (copied.List() |> List.map _.title) [ "Saved" ] "committed WAL room copied"
                      Expect.equal (copied.Profile "existing") (Some binding) "committed WAL profile copied") ]

let private indexTests =
    testList
        "room index/unit"
        [ testCase "the full room index fits under the wire limit and enforces the retained room cap"
          <| fun () ->
              withDirectorySync "room-index-" (fun root ->
                  use store = ChannelStore.Open root
                  let title = String('\u0001', 255) + "x"

                  for i in 1 .. RoomLimits.maximumRooms do
                      let room = string i

                      let members =
                          [ for j in 1 .. RoomLimits.maximumMembers ->
                                ChannelRouting.memberOf
                                    (sprintf "%d-%d" i j)
                                    (string j + String('x', 64 - (string j).Length))
                                    false ]

                      store.Create(room, title, RoomMode.Mention, members, []) |> ok |> ignore

                  Expect.isError (store.Create("extra", "Extra", RoomMode.Mention, [], [])) "room limit"
                  let rooms = store.List()
                  Expect.hasLength rooms RoomLimits.maximumRooms "all retained rooms in one reply"

                  Expect.isTrue
                      (rooms
                       |> List.forall (fun room -> room.handles.Length = RoomLimits.maximumMembers))
                      "all handles retained"

                  expectWirePage (RoomReply.Listed rooms)
                  store.Delete "1" |> ok
                  store.Create("extra", "Extra", RoomMode.Mention, [], []) |> ok |> ignore) ]

let private patch =
    { title = None
      mode = None
      archived = None
      additions = []
      members = [] }

let private creationTests =
    testList
        "room creation/unit"
        [ testCaseTask "room edits merge disjoint patches and validate removed members"
          <| fun () ->
              withDirectory "room-atomic-edit-" (fun root ->
                  task {
                      use store = Store.Open(Config.storeDirectory root)

                      do!
                          withService store root (fun _ _ _ -> failtest "editing does not wake work") (fun service ->
                              task {
                                  let a = service.Host.CreateSession(settings root) |> ok
                                  let b = service.Host.CreateSession(settings root) |> ok

                                  let! opened =
                                      ask
                                          service
                                          (RoomRequest.Create("Before", RoomMode.Mention, [ sessionSpec a "alpha" ]))

                                  let room = created opened
                                  let memberId = room.members.Head.member_id
                                  let change fields = RoomRequest.Edit(room.room_id, fields)

                                  let! _ =
                                      Task.WhenAll(
                                          ask service (change { patch with title = Some "After" }),
                                          ask
                                              service
                                              (change
                                                  { patch with
                                                      mode = Some RoomMode.Banter
                                                      additions = [ sessionSpec b "bravo" ] })
                                      )

                                  let! current = ask service (RoomRequest.Subscribe(Some room.room_id))
                                  let current = found current
                                  Expect.equal current.title "After" "disjoint title survives"
                                  Expect.equal current.mode RoomMode.Banter "disjoint mode survives"

                                  Expect.sequenceEqual
                                      (List.map (fun (m: RoomMember) -> m.handle) current.members)
                                      [ "alpha"; "bravo" ]
                                      "addition survives"

                                  let! latest =
                                      ask
                                          service
                                          (change
                                              { patch with
                                                  title = Some "Latest"
                                                  members = [ RoomMemberEdit.Remove memberId ] })

                                  Expect.equal (created latest).title "Latest" "last shared-field write wins"

                                  let! refused =
                                      roomRequest
                                          service
                                          "stale"
                                          (change
                                              { patch with
                                                  title = Some "Refused"
                                                  members = [ RoomMemberEdit.SetMuted(memberId, true) ] })

                                  Expect.isError refused "removed member cannot be edited"
                                  let! current = ask service (RoomRequest.Subscribe(Some room.room_id))
                                  Expect.equal (found current).title "Latest" "refusal does not apply other fields"
                              })
                  })

          testCaseTask "startup removes preparing Sessions, directories and bindings while preserving existing Sessions"
          <| fun () ->
              withDirectory "room-crash-" (fun root ->
                  task {
                      use store = Store.Open(Config.storeDirectory root)

                      let create id =
                          store.CreateSession(settings root, None, None, DateTimeOffset.UtcNow, id = SessionId id)
                          |> ok

                      let keep, abandoned = create "keep", create "abandoned"
                      let dir = Directory.CreateDirectory(store.SessionDirectory abandoned.id).FullName
                      File.WriteAllText(Path.Combine(dir, "owned"), "data")

                      let mine =
                          { name = Some "editor"
                            rawPrompt = true }

                      do
                          use rooms = ChannelStore.Open store.Directory
                          rooms.BindProfile("keep", mine)
                          rooms.BindProfile("abandoned", mine)

                          rooms.BindProfile("before-root", mine)
                          rooms.Stage [ "abandoned"; "before-root" ]

                      do!
                          withService store root (fun _ _ _ -> failtest "no replay expected") (fun service ->
                              task {
                                  Expect.isNone (store.Session abandoned.id) "first created root removed"

                                  Expect.isNone
                                      (store.Session(SessionId "before-root"))
                                      "uncreated root remains absent"

                                  Expect.isNone
                                      (service.SessionProfile(SessionId "before-root"))
                                      "binding recorded before creation removed"

                                  Expect.isFalse (Directory.Exists dir) "preparing directory removed"
                                  Expect.isNone (service.SessionProfile abandoned.id) "preparing profile removed"
                                  Expect.equal (store.Session keep.id) (Some keep) "existing session preserved"

                                  Expect.equal
                                      (service.SessionProfile keep.id)
                                      (Some mine)
                                      "existing binding preserved"

                                  use rooms = ChannelStore.Open store.Directory

                                  Expect.isEmpty
                                      (rooms.StagedSessions())
                                      "recovery finished before service construction"
                              })
                  })

          testCaseTask "partial creation hides the provisional Session and rolls it back on failure"
          <| fun () ->
              withDirectory "room-rollback-" (fun root ->
                  task {
                      use store = Store.Open(Config.storeDirectory root)

                      do!
                          withService store root (fun _ _ _ -> failtest "no hidden Session can run") (fun service ->
                              task {
                                  let keep = service.Host.CreateSession(settings root, id = SessionId "keep") |> ok
                                  let provisional = SessionId "preparing"
                                  use ready = new ManualResetEventSlim()
                                  use release = new ManualResetEventSlim()

                                  let newMember id create =
                                      NewSession(ChannelRouting.memberOf id id true, create, ignore) |> Ok

                                  let prepare =
                                      function
                                      | RoomMemberSpec.ExistingSession _ ->
                                          ExistingMember(ChannelRouting.memberOf "keep" "known" false) |> Ok
                                      | RoomMemberSpec.InlineAgent { handle = "first" } ->
                                          let create, _ =
                                              service.PrepareRootSession(
                                                  settings root,
                                                  Some { name = None; rawPrompt = true },
                                                  provisional,
                                                  "preparing",
                                                  None,
                                                  (fun _ -> Error "exists"),
                                                  publishImmediately = false
                                              )

                                          newMember "preparing" (create >> Result.map ignore)
                                      | RoomMemberSpec.InlineAgent _ ->
                                          newMember "failed" (fun () ->
                                              ready.Set()

                                              if not (release.Wait(TimeSpan.FromSeconds 5.)) then
                                                  failtest "no release"

                                              Error "injected failure")

                                  let command =
                                      RoomRequest.Create(
                                          "Partial",
                                          RoomMode.Mention,
                                          [ sessionSpec keep "known"
                                            RoomMemberSpec.InlineAgent(inlineSpec "first")
                                            RoomMemberSpec.InlineAgent(inlineSpec "second") ]
                                      )

                                  let running = Task.Run(fun () -> service.RoomRequest("partial", command, prepare))

                                  try
                                      Expect.isTrue
                                          (ready.Wait(TimeSpan.FromSeconds 5.))
                                          "later member reached the failure point"

                                      Expect.isSome
                                          (store.Session provisional)
                                          "agent.sqlite committed the owned Session"

                                      Expect.isEmpty
                                          (service.OpenSessionSnapshots())
                                          "uncommitted roots are never published"

                                      let entered =
                                          TaskCompletionSource<unit>(
                                              TaskCreationOptions.RunContinuationsAsynchronously
                                          )

                                      let subscription =
                                          task {
                                              entered.SetResult()

                                              return!
                                                  AgentRequests.handle
                                                      service
                                                      (Request.Subscribe("subscribe", Some "preparing"))
                                                      CancellationToken.None
                                          }

                                      do! entered.Task

                                      Expect.isFalse
                                          subscription.IsCompleted
                                          "subscription waits for the exclusive gate"

                                      let side =
                                          Task.Run<Result<string, string>>(fun () ->
                                              service.SideQuestion("preparing", "Hidden?", CancellationToken.None))

                                      release.Set()
                                      let! subscription = subscription.WaitAsync(TimeSpan.FromSeconds 5.)

                                      match ok subscription with
                                      | Notification.Subscribed(_, Some id) ->
                                          Expect.notEqual id "preparing" "rolled-back ID was never selected"
                                      | other -> failtestf "Unexpected subscription %A" other

                                      let! side = side.WaitAsync(TimeSpan.FromSeconds 5.)
                                      Expect.isError side "side question sees only the committed state"
                                  finally
                                      release.Set()

                                  let! result = running.WaitAsync(TimeSpan.FromSeconds 5.)
                                  Expect.equal result (Error "injected failure") "failure returned after cleanup"
                                  Expect.isNone (store.Session provisional) "created Session rolled back"
                                  Expect.isNone (service.SessionProfile provisional) "profile binding rolled back"

                                  Expect.isFalse
                                      (Directory.Exists(store.SessionDirectory provisional))
                                      "Session directory rolled back"

                                  Expect.isSome (store.Session keep.id) "existing Session survives"
                              })
                  })

          testCaseTask "incomplete rollback stops Session requests while provisional rows remain staged"
          <| fun () ->
              withDirectory "room-fatal-rollback-" (fun root ->
                  task {
                      use store = Store.Open(Config.storeDirectory root)
                      let configuration = ClientSettings.State(root, Config.parse "{}" |> ok)
                      use transport = InProcessTransport.create (fun _ _ _ -> Task.FromResult(Ok()))

                      let! services =
                          factory
                              []
                              (fun _ _ _ -> failtest "no hidden Session can run")
                              root
                              configuration
                              CancellationToken.None

                      let fatal =
                          TaskCompletionSource<exn>(TaskCreationOptions.RunContinuationsAsynchronously)

                      use service =
                          AgentService.Open(root, configuration, store, transport, ok services, fatal.SetResult)

                      let id = SessionId "preparing"

                      use database =
                          ChannelDatabase.connect
                              SqliteOpenMode.ReadWrite
                              (Path.Combine(store.Directory, "agent.sqlite"))

                      database.Open()

                      exec
                          database
                          """CREATE TRIGGER fail_rollback BEFORE DELETE ON sessions WHEN OLD.id = 'preparing'
                             BEGIN SELECT RAISE(ABORT, 'test rollback failure'); END;"""

                      let create, publish =
                          service.PrepareRootSession(
                              settings root,
                              None,
                              id,
                              "preparing",
                              None,
                              (fun _ -> Error "exists"),
                              publishImmediately = false
                          )

                      let prepare =
                          function
                          | RoomMemberSpec.InlineAgent { handle = "first" } ->
                              NewSession(
                                  ChannelRouting.memberOf "preparing" "first" true,
                                  create >> Result.map ignore,
                                  publish
                              )
                              |> Ok
                          | _ ->
                              NewSession(
                                  ChannelRouting.memberOf "failed" "second" true,
                                  (fun () -> Error "create failed"),
                                  ignore
                              )
                              |> Ok

                      let request =
                          RoomRequest.Create(
                              "Partial",
                              RoomMode.Mention,
                              [ RoomMemberSpec.InlineAgent(inlineSpec "first")
                                RoomMemberSpec.InlineAgent(inlineSpec "second") ]
                          )

                      try
                          service.RoomRequest("partial", request, prepare) |> ignore
                          failtest "rollback failure must escape the room request"
                      with :? AggregateException as failure ->
                          Expect.isTrue fatal.Task.IsCompletedSuccessfully "rollback failure reaches the fatal path"
                          Expect.equal fatal.Task.Result (failure :> exn) "the fatal path gets the same failure"

                      Expect.isSome (store.Session id) "the failed rollback left the provisional row on disk"
                      Expect.isEmpty (service.OpenSessionSnapshots()) "the provisional Session was never published"

                      let respond request =
                          ClientHandlers.respond (AgentRequests.handle service) request CancellationToken.None

                      let! response = respond (Request.Subscribe("provisional", Some "preparing"))

                      match response with
                      | Notification.Problem problem ->
                          Expect.stringContains problem.text "host is stopping" "queued Session requests are refused"
                      | other -> failtestf "The provisional Session was exposed by %A" other
                  })

          testCaseTask "chat-only room members reject tool binding and keep raw prompts in Plan mode"
          <| fun () ->
              withDirectory "room-chat-only-" (fun root ->
                  task {
                      use store = Store.Open(Config.storeDirectory root)
                      let prompt = "  Stay in character.\r\n\n"
                      let requests = ConcurrentQueue<ModelRequest>()

                      let respond request _ _ =
                          requests.Enqueue request
                          Task.FromResult(reply request "In character.")

                      do!
                          withServiceUsing """{"permissions":{"mode":"plan"}}""" store root respond (fun service ->
                              task {
                                  let spec =
                                      { inlineSpec "writer" with
                                          role_prompt = Some prompt }

                                  let! opened =
                                      ask
                                          service
                                          (RoomRequest.Create(
                                              "Studio",
                                              RoomMode.Mention,
                                              [ RoomMemberSpec.InlineAgent spec ]
                                          ))

                                  let room = created opened
                                  let session = room.members.Head.session_id

                                  let command request =
                                      AgentRequests.handle service request CancellationToken.None

                                  let change =
                                      { BindingRequest.empty with
                                          tools = Some [ "room_read" ] }

                                  let! bound =
                                      command (Request.Control("bind-tools", ControlRequest.Bind(session, change)))

                                  Expect.isError bound "control binding cannot enable tools"

                                  let! submitted =
                                      command (
                                          Request.Message
                                              { id = "send-tools"
                                                target = MessageTarget.Session session
                                                text = "Enable tools"
                                                attachments = []
                                                context_only = false
                                                require_idle = Some true
                                                idle_overrides =
                                                  Some
                                                      { binding = Some change
                                                        max_budget = None } }
                                      )

                                  Expect.isError submitted "idle overrides cannot enable tools or send input"

                                  let! _ =
                                      ask service (RoomRequest.Post(room.room_id, "@writer", DeliveryIntent.Auto))

                                  do! drain service
                                  let request = Seq.exactlyOne requests
                                  Expect.equal request.settings.mode PermissionMode.Plan "the member is in Plan mode"
                                  Expect.isEmpty request.tools "the model sees no tools"
                                  Expect.equal request.instructions prompt "the model sees the raw prompt verbatim"
                              })
                  })

          testCaseTask "startup releases the channel connection when preparing cleanup fails"
          <| fun () ->
              withDirectory "room-startup-failure-" (fun root ->
                  task {
                      use store = Store.Open(Config.storeDirectory root)
                      let path = ChannelDatabase.path store.Directory

                      do
                          use rooms = ChannelStore.Open store.Directory
                          rooms.Stage [ "orphan" ]

                      let sql command =
                          use connection = ChannelDatabase.connect SqliteOpenMode.ReadWrite path
                          connection.Open()
                          exec connection command

                      sql
                          """CREATE TRIGGER fail_cleanup BEFORE DELETE ON staged_sessions
                             BEGIN SELECT RAISE(ABORT, 'test startup cleanup'); END;"""

                      let mutable failure = None

                      try
                          do!
                              withService store root (fun _ _ _ -> failtest "no model call") (fun _ ->
                                  failtest "startup must fail")
                      with :? SqliteException as error ->
                          failure <- Some error.Message

                      Expect.isTrue
                          (failure
                           |> Option.exists (fun message -> message.Contains "test startup cleanup"))
                          "the original cleanup error is propagated"

                      Expect.isFalse (File.Exists(path + "-wal")) "no connection is holding the WAL open"
                      sql "DROP TRIGGER fail_cleanup;"

                      do!
                          withService store root (fun _ _ _ -> failtest "no model call") (fun _ ->
                              use rooms = ChannelStore.Open store.Directory
                              Expect.isEmpty (rooms.StagedSessions()) "retry cleans the same preparation"
                              Task.FromResult())
                  }) ]

let private withRouterTurn body =
    withDirectory "room-turn-" (fun root ->
        task {
            use store = ChannelStore.Open root
            let isolated = ConcurrentDictionary<string, string>()
            let notifications = ConcurrentQueue<Notification>()

            let driver =
                { send =
                    fun session receipt _ ->
                        Expect.isTrue (isolated.TryAdd(session, receipt)) "one isolated turn per Session"
                        Ok()
                  admission =
                    fun session ->
                        if isolated.ContainsKey session then
                            Error IsolatedSendError.Busy
                        else
                            Ok()
                  wakeOrdinary = fun _ -> failtest "no ordinary input"
                  status =
                    fun _ ->
                        Some
                            { state = SessionRunState.Idle
                              question = None }
                  isolatedInput =
                    fun session ->
                        match isolated.TryGetValue session with
                        | true, receipt -> Some receipt
                        | _ -> None
                  head = fun _ -> Some "assistant"
                  attached = fun _ _ -> false }

            use router = new ChannelRouter(store, driver, notifications.Enqueue, raise)

            let request command =
                let prepare =
                    function
                    | RoomMemberSpec.ExistingSession(session, Some handle) ->
                        Ok(ExistingMember(ChannelRouting.memberOf session handle false))
                    | _ -> failtest "use an existing member with a handle"

                router.Request(requestId (), command, prepare, fun _ -> failtest "no staged Sessions")

            let create title mode members =
                let specs =
                    members
                    |> List.map (fun name -> RoomMemberSpec.ExistingSession(name, Some name))

                request (RoomRequest.Create(title, mode, specs)) |> ok |> created

            let origin = create "Origin" RoomMode.Banter [ "alpha"; "beta" ]
            let destination = create "Destination" RoomMode.Mention [ "alpha" ]

            request (RoomRequest.Post(origin.room_id, "@alpha", DeliveryIntent.Auto))
            |> ok
            |> ignore

            do! eventually 5. "isolated room delivery dispatched" (fun () -> isolated.ContainsKey "alpha")

            let event event = router.OnEvent("alpha", event)

            let attach () =
                event (ChannelMemberEvent.Input isolated["alpha"])

            let finish () =
                let removed, _ = isolated.TryRemove "alpha"
                Expect.isTrue removed "the isolated turn was active"
                event ChannelMemberEvent.StateChanged

            let deltas () =
                notifications.ToArray()
                |> Array.choose (function
                    | Notification.RoomDelta(room, memberId, handle, text) -> Some(room, memberId, handle, text)
                    | _ -> None)

            do! body store router request origin destination event attach finish deltas
        })

let private turnTests =
    testList
        "room turn/unit"
        [ for name, destinations, notice, expected, followUp in
              [ "plain final reply", [], false, [ "final reply" ], true
                "post to origin", [ true ], false, [ "explicit post" ], true
                "post to another room", [ false ], false, [], false
                "post here then elsewhere", [ true; false ], false, [ "explicit post" ], true
                "notice after posting here", [ true ], true, [ "explicit post" ], false
                "notice after final reply", [], true, [], false ] do
              testCaseTask name
              <| fun () ->
                  withRouterTurn (fun store router request origin destination event attach finish deltas ->
                      task {
                          event (ChannelMemberEvent.Delta "before attachment")
                          attach ()
                          event (ChannelMemberEvent.Delta "after attachment")
                          event (ChannelMemberEvent.Assistant("assistant", Some "earlier reply"))

                          for here in destinations do
                              let room = if here then origin else destination

                              router.Send("alpha", "assistant", "#" + room.room_id, "explicit post", [])
                              |> ok
                              |> ignore

                          if notice then
                              event ChannelMemberEvent.Notice

                          event (ChannelMemberEvent.Assistant("assistant", Some "final reply"))
                          event (ChannelMemberEvent.Delta "latest")
                          finish ()

                          let timeline = request (RoomRequest.History(origin.room_id, None)) |> ok |> history

                          let replies =
                              timeline
                              |> List.filter (fun message -> message.sender_kind = RoomActorKind.Agent)

                          Expect.equal
                              (List.map _.content replies)
                              expected
                              "settlement writes the expected agent messages"

                          let notices =
                              timeline
                              |> List.filter (fun message -> message.sender_kind = RoomActorKind.System)

                          Expect.equal
                              notices.Length
                              (if followUp then 0 else 1)
                              "cancelled Banter turns publish one notice"

                          let pending = store.ActiveDeliveries() |> List.map _.sessionId

                          Expect.equal
                              pending
                              (if followUp then [ "beta" ] else [])
                              "settlement controls the Banter batch"

                          let other =
                              request (RoomRequest.History(destination.room_id, None)) |> ok |> history

                          let expectedOther =
                              if List.contains false destinations then
                                  [ "explicit post" ]
                              else
                                  []

                          Expect.equal
                              (List.map _.content other)
                              expectedOther
                              "cross-room posts are retained in their destination"

                          let memberId = origin.members.Head.member_id
                          let delta text = origin.room_id, memberId, "alpha", text

                          let expectedDeltas =
                              if destinations.IsEmpty then
                                  [| delta "after attachment"; delta "latest" |]
                              else
                                  [| delta "after attachment" |]

                          Expect.equal
                              (deltas ())
                              expectedDeltas
                              "deltas require attachment and stop after an explicit post"
                      })

          testCaseTask "a notice before attachment survives the receipt and final assistant reply"
          <| fun () ->
              withRouterTurn (fun store _ request origin _ event attach finish _ ->
                  task {
                      event ChannelMemberEvent.Notice
                      attach ()
                      event (ChannelMemberEvent.Assistant("assistant", Some "would be a reply"))
                      finish ()

                      let timeline = request (RoomRequest.History(origin.room_id, None)) |> ok |> history

                      Expect.sequenceEqual
                          (List.map _.sender_kind timeline)
                          [ RoomActorKind.User; RoomActorKind.System ]
                          "failure still cancels the reply"

                      Expect.isEmpty (store.ActiveDeliveries()) "failure cancels the rest of the Banter batch"
                  })

          for change in [ "delete"; "remove"; "mute"; "archive"; "remove Session" ] do
              testCaseTask $"late deltas stop after %s{change}"
              <| fun () ->
                  withRouterTurn (fun store router request origin _ event attach finish deltas ->
                      task {
                          attach ()
                          event (ChannelMemberEvent.Delta "live")

                          let memberId = origin.members.Head.member_id

                          match change with
                          | "delete" -> request (RoomRequest.Delete origin.room_id) |> ok |> ignore
                          | "remove Session" -> router.RemoveSession("alpha", false)
                          | _ ->
                              let fields =
                                  match change with
                                  | "remove" ->
                                      { patch with
                                          members = [ RoomMemberEdit.Remove memberId ] }
                                  | "mute" ->
                                      { patch with
                                          members = [ RoomMemberEdit.SetMuted(memberId, true) ] }
                                  | _ -> { patch with archived = Some true }

                              let edit = RoomRequest.Edit(origin.room_id, fields)
                              Expect.isError (request edit) "membership and archive edits require a settled exchange"
                              event ChannelMemberEvent.Notice
                              finish ()
                              request edit |> ok |> ignore

                          event (ChannelMemberEvent.Delta "stale")

                          Expect.equal
                              (deltas ())
                              [| origin.room_id, memberId, "alpha", "live" |]
                              "only the active room receives deltas"

                          Expect.isEmpty (store.ActiveDeliveries()) "the affected room exchange is gone"
                          Expect.isFalse router.HasReadyWork "revocation also clears the in-memory turn"
                      }) ]

let private routingTests =
    testList
        "room routing/unit"
        [ testCaseTask "sixteen maximal escaped approvals fit in room subscription and update frames"
          <| fun () ->
              withDirectory "room-question-budget-" (fun root ->
                  task {
                      use store = Store.Open(Config.storeDirectory root)
                      let config = """{"permissions":{"mode":"ask","ask":["room_send"]}}"""

                      let arguments =
                          "{\"message\":\"" + String('<', ClientLimits.maxQuestionUtf8Bytes) + "\"}"

                      let respond request _ _ =
                          callTool
                              request
                              { id = "approval"
                                name = ChannelTool.name
                                arguments = arguments }
                          |> Task.FromResult

                      do!
                          withServiceUsing config store root respond (fun service ->
                              task {
                                  let sessions =
                                      [ for i in 1 .. RoomLimits.maximumMembers ->
                                            let session =
                                                service.Host.CreateSession(
                                                    { settings root with
                                                        tools = Set.singleton ChannelTool.name }
                                                )
                                                |> ok

                                            session, sessionSpec session $"worker%d{i}" ]

                                  let! opened =
                                      ask
                                          service
                                          (RoomRequest.Create("Approvals", RoomMode.Mention, List.map snd sessions))

                                  let room = created opened
                                  let! _ = ask service (RoomRequest.Post(room.room_id, "@all", DeliveryIntent.Auto))

                                  let current () =
                                      service.RoomRequest(
                                          "subscribe",
                                          RoomRequest.Subscribe(Some room.room_id),
                                          (fun _ -> failtest "read only")
                                      )
                                      |> ok
                                      |> found

                                  do!
                                      eventually 5. "all room approvals appear" (fun () ->
                                          (current ()).members
                                          |> List.forall (fun member_ -> member_.question.IsSome))

                                  let projected = current ()

                                  let full =
                                      { projected with
                                          members =
                                              List.map2
                                                  (fun ((session: Session), _) (member_: RoomMember) ->
                                                      let question =
                                                          (service.ObserveSession session.id)
                                                              .Value.snapshot.question.Value

                                                      let preview = member_.question.Value

                                                      Expect.equal
                                                          preview.id
                                                          question.id
                                                          "the exact question ID is answerable"

                                                      Expect.equal
                                                          preview.options
                                                          question.options
                                                          "answer choices are kept verbatim"

                                                      Expect.isLessThan
                                                          preview.text.Length
                                                          question.text.Length
                                                          "full text stays in the Session"

                                                      { member_ with
                                                          question = Some question })
                                                  sessions
                                                  projected.members }

                                  Expect.isGreaterThan
                                      (Notification.RoomUpdated full |> Protocol.encode |> Encoding.UTF8.GetByteCount)
                                      ClientLimits.maxObjectUtf8Bytes
                                      "the original approvals would exceed the wire limit"

                                  for notification in
                                      [ Notification.Room("subscribe", RoomReply.Subscribed(Some projected))
                                        Notification.RoomUpdated projected ] do
                                      let encoded = NotificationLine.encode notification

                                      Expect.isLessThan
                                          (Encoding.UTF8.GetByteCount encoded)
                                          (ClientLimits.maxObjectUtf8Bytes / 2)
                                          "sixteen previews leave ample space under the line limit"

                                      Expect.equal
                                          (ClientProtocol.decode ClientLimits.maxObjectUtf8Bytes encoded)
                                          (Ok notification)
                                          "the wire carries the original notification"
                              })
                  })

          testCaseTask "a shared root exposes and accepts a question only in the room that owns its isolated turn"
          <| fun () ->
              withDirectory "room-scope-" (fun root ->
                  task {
                      use store = Store.Open(Config.storeDirectory root)
                      let mutable steps = 0
                      let target = TaskCompletionSource<string>()
                      let config = """{"permissions":{"mode":"ask","ask":["room_send"]}}"""

                      let respond request _ (token: CancellationToken) =
                          task {
                              match Interlocked.Increment(&steps) with
                              | 1 ->
                                  let! room = target.Task.WaitAsync token

                                  return
                                      callTool
                                          request
                                          { id = "permission"
                                            name = ChannelTool.name
                                            arguments =
                                              HostJson.serialize
                                                  {| target = "#" + room
                                                     message = "A draft" |} }
                              | 3
                              | 5 ->
                                  return
                                      callTool
                                          request
                                          { id = "question"
                                            name = "ask_user"
                                            arguments =
                                              """{"question":"Which direction?","options":["North","South"]}""" }
                              | _ -> return reply request "Completed."
                          }

                      do!
                          withServiceUsing config store root respond (fun service ->
                              task {
                                  let worker =
                                      service.Host.CreateSession(
                                          { settings root with
                                              tools = Set.ofList [ "ask_user"; ChannelTool.name ] }
                                      )
                                      |> ok

                                  let session = BackendProjection.sessionText worker.id

                                  let! first =
                                      ask
                                          service
                                          (RoomRequest.Create(
                                              "First",
                                              RoomMode.Mention,
                                              [ sessionSpec worker "worker" ]
                                          ))

                                  let! second =
                                      ask
                                          service
                                          (RoomRequest.Create(
                                              "Second",
                                              RoomMode.Mention,
                                              [ sessionSpec worker "worker" ]
                                          ))

                                  let first, second = created first, created second
                                  target.SetResult first.room_id

                                  let command request =
                                      AgentRequests.handle service request CancellationToken.None

                                  let read room =
                                      service.RoomRequest(
                                          requestId (),
                                          RoomRequest.Subscribe(Some room),
                                          (fun _ -> failtest "read only")
                                      )
                                      |> ok
                                      |> found
                                      |> _.members
                                      |> List.exactlyOne

                                  let! _ =
                                      ask
                                          service
                                          (RoomRequest.Post(
                                              first.room_id,
                                              "@worker wake in first room",
                                              DeliveryIntent.Auto
                                          ))

                                  do!
                                      eventually 5. "the owning room publishes its question" (fun () ->
                                          (read first.room_id).question.IsSome)

                                  let question = (read first.room_id).question.Value

                                  Expect.equal
                                      question.kind
                                      QuestionKind.Approval
                                      "the owning room exposes its permission prompt"

                                  Expect.isNone
                                      (read second.room_id).question
                                      "another room has no question for the shared root"

                                  Expect.isNone (read second.room_id).turn_active "another room owns no running turn"

                                  let! stale =
                                      command (Request.Answer(requestId (), session, question.id + "-stale", "Deny"))

                                  Expect.isError stale "the Session validates the waiting question ID"
                                  let! answered = command (Request.Answer(requestId (), session, question.id, "Deny"))

                                  match answered with
                                  | Ok(Notification.Accepted(_, target, id, _)) ->
                                      Expect.equal (target, id) (session, question.id) "the owning room can answer"
                                  | other -> failtestf "Expected answer acknowledgment, got %A" other

                                  do! drain service

                                  service.Host.Send(worker.id, [ Part.Text "Ask privately" ]) |> ok |> ignore

                                  let privateQuestion () =
                                      service.ObserveSession worker.id
                                      |> Option.bind (fun entry -> entry.snapshot.question)

                                  do!
                                      eventually 5. "the private Session publishes its question" (fun () ->
                                          (privateQuestion ()).IsSome)

                                  let question = (privateQuestion ()).Value

                                  for room in [ first; second ] do
                                      Expect.isNone
                                          (read room.room_id).question
                                          "private prompts are absent from both rooms"

                                  let! answered =
                                      AgentRequests.handle
                                          service
                                          (Request.Answer(requestId (), session, question.id, "South"))
                                          CancellationToken.None

                                  answered |> ok |> ignore
                                  do! drain service

                                  let! _ =
                                      ask
                                          service
                                          (RoomRequest.Post(
                                              first.room_id,
                                              "@worker cancel this turn",
                                              DeliveryIntent.Auto
                                          ))

                                  do!
                                      eventually 5. "the new room turn is waiting" (fun () ->
                                          (read first.room_id).question.IsSome)

                                  let! cancelled =
                                      command (Request.Control(requestId (), ControlRequest.Cancel(session, None)))

                                  match cancelled with
                                  | Ok(Notification.Accepted(_, actual, _, _)) ->
                                      Expect.equal actual session "the member Session can cancel"
                                  | other -> failtestf "Expected cancellation acknowledgment, got %A" other

                                  do! drain service
                              })
                  })

          testCaseTask "concurrent Continue requests admit one round while busy"
          <| fun () ->
              withDirectory "room-continue-" (fun root ->
                  task {
                      use store = Store.Open(Config.storeDirectory root)

                      let release =
                          TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                      let respond request _ (token: CancellationToken) =
                          task {
                              do! release.Task.WaitAsync(token)
                              return reply request "One round."
                          }

                      do!
                          withService store root respond (fun service ->
                              task {
                                  let! opened =
                                      ask
                                          service
                                          (RoomRequest.Create(
                                              "Banter",
                                              RoomMode.Banter,
                                              [ RoomMemberSpec.InlineAgent(inlineSpec "worker") ]
                                          ))

                                  let room = created opened
                                  let operation = RoomRequest.Continue room.room_id

                                  let submit id =
                                      task {
                                          let! result = roomRequest service id operation
                                          return id, result
                                      }

                                  let! replies = Task.WhenAll(submit "first", submit "second")

                                  let admitted =
                                      replies
                                      |> Array.choose (fun (id, result) ->
                                          Result.toOption result |> Option.map (fun reply -> id, reply))

                                  let id, receipt = Array.exactlyOne admitted
                                  Expect.equal receipt (RoomReply.Continued room.room_id) "room continued"

                                  let refused =
                                      replies
                                      |> Array.pick (
                                          snd
                                          >> function
                                              | Error reason -> Some reason
                                              | Ok _ -> None
                                      )

                                  Expect.stringContains
                                      refused
                                      "queued deliveries"
                                      "the losing request is refused in the routing gate"

                                  let! replay = roomRequest service id operation
                                  Expect.isError replay "Continue has no replay while busy"

                                  let! edited =
                                      roomRequest
                                          service
                                          "active-edit"
                                          (RoomRequest.Edit(
                                              room.room_id,
                                              { patch with
                                                  mode = Some RoomMode.Mention }
                                          ))

                                  Expect.isError edited "pacing cannot change during an exchange"

                                  release.SetResult()
                                  do! drain service

                                  let! updated =
                                      ask
                                          service
                                          (RoomRequest.Edit(
                                              room.room_id,
                                              { patch with
                                                  mode = Some RoomMode.Mention }
                                          ))

                                  Expect.equal
                                      (created updated).mode
                                      RoomMode.Mention
                                      "pacing can change after settlement"
                              })
                  })

          testCaseTask "escaped history pages stay within one wire line and synchronize all messages"
          <| fun () ->
              withDirectory "room-history-bytes-" (fun root ->
                  task {
                      use store = Store.Open(Config.storeDirectory root)

                      do!
                          withService store root (fun _ _ _ -> failtest "notes do not wake members") (fun service ->
                              task {
                                  let! opened = ask service (RoomRequest.Create("History", RoomMode.Mention, []))
                                  let room = (created opened).room_id
                                  let expected = ResizeArray<RoomMessage>()

                                  for index in 1 .. (2 * RoomLimits.historyPageSize) do
                                      let content =
                                          String('\u0001', int RoomLimits.maximumContentBytes - 1)
                                          + string (char (64 + index))

                                      let! reply =
                                          ask service (RoomRequest.Post(room, content, DeliveryIntent.NoteOnly))

                                      expected.Add(posted reply)

                                  let messages = ResizeArray<RoomMessage>()
                                  let mutable after = None
                                  let mutable more = true

                                  while more do
                                      let! reply = ask service (RoomRequest.History(room, after))

                                      expectWirePage reply

                                      match reply with
                                      | RoomReply.History page ->
                                          Expect.isNonEmpty page.messages "a page never stalls"

                                          if after.IsNone then
                                              Expect.hasLength
                                                  page.messages
                                                  8
                                                  "fixed-size page fits worst-case escaping"

                                          messages.AddRange page.messages

                                          Expect.isLessThanOrEqual
                                              messages.Count
                                              expected.Count
                                              "messages arrive once"

                                          for next in Option.toList page.next_after do
                                              Expect.equal
                                                  next
                                                  (List.last page.messages).seq
                                                  "cursor uses the actual last sequence"

                                          after <- page.next_after
                                          more <- after.IsSome
                                      | other -> failtestf "Expected History, got %A" other

                                  Expect.isTrue
                                      (List.ofSeq messages = List.ofSeq expected)
                                      "all 16 messages round-trip without omissions"
                              })
                  })

          testCaseTask "Mention routes only eligible user mentions and deduplicates human posts"
          <| fun () ->
              withDirectory "room-mention-" (fun root ->
                  task {
                      use store = Store.Open(Config.storeDirectory root)
                      let requests = ConcurrentQueue<ModelRequest>()

                      let respond request _ _ =
                          requests.Enqueue request
                          Task.FromResult(reply request "Done, @beta and @all.")

                      do!
                          withService store root respond (fun service ->
                              task {
                                  let a = service.Host.CreateSession(settings root) |> ok
                                  let b = service.Host.CreateSession(settings root) |> ok

                                  let! opened =
                                      ask
                                          service
                                          (RoomRequest.Create(
                                              "Review",
                                              RoomMode.Mention,
                                              [ sessionSpec a "alpha"; sessionSpec b "beta" ]
                                          ))

                                  let room = created opened
                                  let id = room.room_id
                                  let! _ = ask service (RoomRequest.Post(id, "@all", DeliveryIntent.NoteOnly))

                                  let! _ =
                                      ask service (RoomRequest.Post(id, "@missing and ./@beta", DeliveryIntent.Auto))

                                  Expect.isEmpty requests "notes and ineligible mentions wake nobody"

                                  let wake = RoomRequest.Post(id, "@ALPHA @alpha", DeliveryIntent.Auto)
                                  let! result = roomRequest service "post" wake
                                  do! drain service
                                  let! repeated = roomRequest service "post" wake
                                  Expect.equal repeated result "one durable message per human post ID"

                                  let! conflict =
                                      roomRequest
                                          service
                                          "post"
                                          (RoomRequest.Post(id, "changed", DeliveryIntent.Auto))

                                  Expect.isError conflict "changed payload cannot reuse the accepted ID"
                                  Expect.hasLength requests 1 "duplicates and assistant prose stay inert"

                                  Expect.stringContains
                                      (input (Seq.exactlyOne requests))
                                      room.members.Head.member_id
                                      "structured prompt contains member IDs"

                                  let! _ =
                                      ask
                                          service
                                          (RoomRequest.Edit(
                                              id,
                                              { patch with
                                                  members =
                                                      [ RoomMemberEdit.SetMuted(room.members[1].member_id, true) ] }
                                          ))

                                  let! _ = ask service (RoomRequest.Post(id, "@all", DeliveryIntent.Auto))
                                  do! drain service
                                  Expect.hasLength requests 2 "@all wakes only the unmuted member"
                                  let! timeline = ask service (RoomRequest.History(id, None))

                                  Expect.sequenceEqual
                                      (history timeline |> List.map _.handle)
                                      [ "You"; "You"; "You"; "alpha"; "You"; "alpha" ]
                                      "each admitted post and agent reply is persisted once"
                              })
                  })

          testCaseTask "room wakes use each coding member’s bound sandbox workspace"
          <| fun () ->
              withDirectory "room-workdirs-" (fun root ->
                  task {
                      let directory name =
                          Directory.CreateDirectory(Path.Combine(root, name)).FullName

                      let data, alpha, beta, temp =
                          directory "data", directory "alpha", directory "beta", directory "scratch"

                      use store = Store.Open(Config.storeDirectory data)
                      let requests = ConcurrentQueue<ModelRequest>()

                      let respond request _ _ =
                          requests.Enqueue request
                          Task.FromResult(reply request "Done.")

                      do!
                          withService store data respond (fun service ->
                              task {
                                  let coding handle workdir =
                                      RoomMemberSpec.InlineAgent
                                          { inlineSpec handle with
                                              chat_only = false
                                              workdir = Some workdir }

                                  let! opened =
                                      ask
                                          service
                                          (RoomRequest.Create(
                                              "Workspaces",
                                              RoomMode.Mention,
                                              [ coding "alpha" alpha; coding "beta" beta ]
                                          ))

                                  let room = created opened
                                  let! _ = ask service (RoomRequest.Post(room.room_id, "@all", DeliveryIntent.Auto))
                                  do! drain service

                                  Expect.sequenceEqual
                                      (requests |> Seq.map (fun request -> request.settings.directory) |> Seq.sort)
                                      ([ alpha; beta ] |> List.sort)
                                      "each isolated wake uses its own Session settings"

                                  for request in requests do
                                      let own = request.settings.directory
                                      let other = if own = alpha then beta else alpha

                                      let policy =
                                          Sandbox.policy (ShellAccess.Workspace NetworkAccess.Offline) data own temp
                                          |> ok

                                      let binds = Sandbox.bubblewrapArguments policy [] |> List.windowed 3
                                      Expect.contains binds [ "--bind"; own; own ] "the current workdir is writable"

                                      Expect.isFalse
                                          (List.contains [ "--bind"; other; other ] binds)
                                          "the peer's workdir stays read-only"

                                      Expect.contains
                                          binds
                                          [ "--tmpfs"; data; "--remount-ro" ]
                                          "Galatea data remains hidden"
                              })
                  })

          testCaseTask "Banter chooses mentions then rotates, writes before dispatch, and sends raw natural prompts"
          <| fun () ->
              withDirectory "room-banter-" (fun root ->
                  task {
                      use store = Store.Open(Config.storeDirectory root)
                      let requests = ConcurrentQueue<ModelRequest>()

                      let entered =
                          TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                      let release =
                          TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                      let responder request _ (token: CancellationToken) =
                          task {
                              requests.Enqueue request

                              if requests.Count = 1 then
                                  entered.SetResult()
                                  do! release.Task.WaitAsync(token)

                              return reply request ("line from " + defaultArg request.settings.instructions "")
                          }

                      do!
                          withService store root responder (fun service ->
                              task {
                                  let! result =
                                      ask
                                          service
                                          (RoomRequest.Create(
                                              "Story",
                                              RoomMode.Banter,
                                              [ "alpha"; "beta"; "gamma" ]
                                              |> List.map (inlineSpec >> RoomMemberSpec.InlineAgent)
                                          ))

                                  let room = created result
                                  let id = room.room_id

                                  let! post =
                                      ask service (RoomRequest.Post(id, "Hey @beta and @BETA", DeliveryIntent.Auto))

                                  Expect.equal (posted post).handle "You" "user message committed"

                                  try
                                      do! entered.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                                      Expect.hasLength requests 1 "second model cannot start before first completes"

                                      Expect.isFalse
                                          (service.TrySealIfDrained(fun () -> true))
                                          "idle supervisor cannot seal while routing is active"
                                  finally
                                      release.SetResult()

                                  do! drain service
                                  let first, second = requests.ToArray()[0], requests.ToArray()[1]
                                  Expect.equal first.settings.instructions (Some "Play beta.") "selected role"
                                  Expect.equal first.instructions "Play beta." "raw role prompt"
                                  Expect.isEmpty first.tools "chat-only has no tools"
                                  Expect.stringContains (input first) "You: Hey @beta and @BETA" "natural user line"
                                  Expect.isFalse ((input second).Contains "[Harness:") "clean script format"

                                  Expect.stringContains
                                      (input second)
                                      "beta: line from Play beta."
                                      "first reply committed before the next model starts"

                                  let! continued = ask service (RoomRequest.Continue id)

                                  match continued with
                                  | RoomReply.Continued target -> Expect.equal target id "continued the room"
                                  | other -> failtestf "Expected Continued, got %A" other

                                  do! drain service
                                  let! timeline = ask service (RoomRequest.History(id, None))

                                  Expect.equal
                                      (history timeline |> List.map _.handle)
                                      [ "You"; "beta"; "alpha"; "beta"; "gamma" ]
                                      "Continue writes only agent replies"
                              })
                  })

          for action in [ "Interrupting"; "Failing" ] do
              testCaseTask (action + " a Banter turn aborts its batch and keeps a separate round queued")
              <| fun () ->
                  withDirectory "room-cancel-chain-" (fun root ->
                      task {
                          use store = Store.Open(Config.storeDirectory root)
                          let starts = ConcurrentQueue<string>()

                          let entered =
                              TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                          let release =
                              TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                          let respond request _ (token: CancellationToken) =
                              task {
                                  let handle =
                                      if (input request).StartsWith("You are beta ", StringComparison.Ordinal) then
                                          "beta"
                                      else
                                          "alpha"

                                  starts.Enqueue handle

                                  if starts.Count = 1 then
                                      entered.SetResult()
                                      do! release.Task.WaitAsync token

                                      return
                                          Error
                                              { kind = ProviderErrorKind.InvalidRequest
                                                message = "Injected failure."
                                                started = true
                                                retryAfter = None }
                                  else
                                      return reply request "Independent reply."
                              }

                          do!
                              withService store root respond (fun service ->
                                  task {
                                      let! opened =
                                          ask
                                              service
                                              (RoomRequest.Create(
                                                  "Story",
                                                  RoomMode.Banter,
                                                  [ "alpha"; "beta" ]
                                                  |> List.map (inlineSpec >> RoomMemberSpec.InlineAgent)
                                              ))

                                      let room = created opened
                                      let alpha = room.members.Head

                                      try
                                          let! _ =
                                              ask
                                                  service
                                                  (RoomRequest.Post(room.room_id, "First round", DeliveryIntent.Auto))

                                          do! entered.Task.WaitAsync(TimeSpan.FromSeconds 5.)

                                          let! _ =
                                              ask
                                                  service
                                                  (RoomRequest.Post(
                                                      room.room_id,
                                                      "@beta second round",
                                                      DeliveryIntent.Auto
                                                  ))

                                          use rooms = ChannelStore.Open store.Directory
                                          let wakes = rooms.ActiveDeliveries()
                                          Expect.hasLength wakes 4 "both rounds stay in FIFO"

                                          Expect.hasLength
                                              (List.distinct (List.map _.batchId wakes))
                                              2
                                              "each round retains its own batch"

                                          Expect.hasLength
                                              (List.filter
                                                  (fun (wake: RoomDelivery) ->
                                                      wake.state <> RoomDeliveryState.Pending)
                                                  wakes)
                                              1
                                              "one in flight across batches"

                                          for change in
                                              [ RoomMemberEdit.Remove alpha.member_id
                                                RoomMemberEdit.SetMuted(alpha.member_id, true) ] do
                                              let! refused =
                                                  roomRequest
                                                      service
                                                      (requestId ())
                                                      (RoomRequest.Edit(
                                                          room.room_id,
                                                          { patch with members = [ change ] }
                                                      ))

                                              Expect.isError refused "membership cannot change during the exchange"

                                          if action = "Interrupting" then
                                              service.Host.Interrupt(SessionId alpha.session_id)
                                      finally
                                          release.TrySetResult() |> ignore

                                      do! drain service

                                      Expect.sequenceEqual
                                          starts
                                          [ "alpha"; "beta"; "alpha" ]
                                          "only the second batch continues"

                                      let! transcript = ask service (RoomRequest.History(room.room_id, None))

                                      Expect.sequenceEqual
                                          (history transcript |> List.map _.sender_kind)
                                          [ RoomActorKind.User
                                            RoomActorKind.User
                                            RoomActorKind.System
                                            RoomActorKind.Agent
                                            RoomActorKind.Agent ]
                                          "interruption is visible before the next batch"
                                  })
                      }) ]

let private toolTests =
    testList
        "room tools/unit"
        [ testCaseTask "room_send accepts explicit wake IDs or handles and yields only after admission"
          <| fun () ->
              withDirectory "room-tools-" (fun root ->
                  task {
                      use store = ChannelStore.Open root
                      let notices = ConcurrentQueue<Notification>()

                      let driver =
                          { send = fun _ _ _ -> failtest "all Sessions are busy"
                            admission = fun _ -> Error IsolatedSendError.Busy
                            wakeOrdinary = fun _ -> failtest "there is no ordinary work"
                            status =
                              fun _ ->
                                  Some
                                      { state = SessionRunState.Running
                                        question = None }
                            isolatedInput = fun _ -> None
                            head = fun _ -> Some "tool-turn"
                            attached = fun _ _ -> false }

                      use router = new ChannelRouter(store, driver, notices.Enqueue, raise)

                      let prepare =
                          function
                          | RoomMemberSpec.ExistingSession(id, Some handle) ->
                              ExistingMember(ChannelRouting.memberOf id handle false) |> Ok
                          | other -> failtestf "Unexpected member %A" other

                      let create title members =
                          router.Request(
                              requestId (),
                              RoomRequest.Create(title, RoomMode.Mention, members),
                              prepare,
                              ignore
                          )
                          |> ok
                          |> created

                      let sender = RoomMemberSpec.ExistingSession("writer", Some "writer")

                      let workers =
                          [ for index in 1..6 ->
                                RoomMemberSpec.ExistingSession($"worker%d{index}", Some $"worker%d{index}") ]

                      let first = create "First" (sender :: workers)

                      let second =
                          create "Second" [ sender; RoomMemberSpec.ExistingSession("other", Some "other") ]

                      let adapter =
                          ChannelTool.create (fun (SessionId id) (MessageId turn) target text wake ->
                              router.Send(id, turn, target, text, wake))

                      let mutable yields = 0

                      let context =
                          { session = SessionId "writer"
                            turn = MessageId "tool-turn"
                            settings = settings root
                            directory = root
                            sessionDirectory = root
                            reviewedPath = None
                            commitObservation = fun run -> run ()
                            yieldTurn = fun () -> yields <- yields + 1
                            write = ignore
                            save = fun _ _ -> failtest "room_send does not save files" }

                      let send target text wake =
                          let fields =
                              Map.ofList
                                  [ "target", HostJson.serializeToElement target
                                    "message", HostJson.serializeToElement text
                                    "wait", HostJson.serializeToElement true ]

                          let args =
                              wake
                              |> Option.map (fun (ids: string list) ->
                                  fields.Add("wake", HostJson.serializeToElement ids))
                              |> Option.defaultValue fields
                              |> HostJson.serialize

                          adapter.run context args CancellationToken.None

                      let text =
                          function
                          | Outcome.Returned parts -> BackendProjection.textOf parts
                          | other -> failtestf "Expected a tool result, got %A" other

                      let! note = send ("#" + first.room_id) "@worker1" None
                      Expect.stringContains (text note) "Posted" "ordinary note"
                      Expect.equal yields 0 "bare wait does not yield"
                      let! rejected = send "@worker1" "refused" (Some [ "worker1" ])

                      match rejected with
                      | Outcome.Failed _ -> ()
                      | other -> failtestf "Expected refused DM, got %A" other

                      let wake =
                          first.members.Tail
                          |> List.mapi (fun index m -> if index % 2 = 0 then m.member_id else m.handle)

                      let! queued = send ("#" + first.room_id) "Please review" (Some wake)
                      Expect.stringContains (text queued) "Posted" "explicit wake post admitted"
                      Expect.equal yields 1 "successfully queued wakes yield"
                      let! extra = send ("#" + first.room_id) "More context" (Some [ "worker1" ])
                      Expect.stringContains (text extra) "Posted" "budget exhaustion still posts"
                      Expect.equal yields 1 "an existing pending wake does not grant a new yield"
                      let! exhausted = send ("#" + second.room_id) "Across rooms" (Some [ "other" ])
                      Expect.stringContains (text exhausted) "Posted" "budget crosses room boundaries"
                      Expect.equal yields 1 "exhaustion does not yield"
                      let timeline = store.Read(second.room_id, None, [], 16)

                      Expect.equal
                          (timeline |> List.map _.sender_kind)
                          [ RoomActorKind.Agent; RoomActorKind.System ]
                          "exhaustion posts a timeline notice"

                      Expect.hasLength (store.ActiveDeliveries()) 6 "exactly six fresh wakes"

                      Expect.isFalse
                          (router.TrySealIfDrained((fun () -> false), fun () -> true))
                          "pending handoff keeps the host alive"

                      Expect.isError
                          (router.Read("other", "#" + first.room_id, None, None, 16))
                          "nonmembers cannot read"

                      let page = router.Read("writer", "#" + first.room_id, Some 1L, None, 1) |> ok
                      Expect.hasLength page 1 "bounded history"
                      Expect.equal page.Head.content "Please review" "room_read cursor is exclusive"
                  })

          testCaseTask "a detached room_send cannot use another turn's posting credit or wake budget"
          <| fun () ->
              withDirectory "room-detached-send-" (fun root ->
                  task {
                      use store = Store.Open(Config.storeDirectory root)

                      let respond (request: ModelRequest) _ _ =
                          let firstStep =
                              match List.tryLast request.messages with
                              | Some { body = MessageBody.Input _ } -> true
                              | _ -> false

                          (if request.settings.model = "writer" && firstStep then
                               callTool
                                   request
                                   { id = request.messages |> List.last |> _.id |> BackendProjection.messageText
                                     name = "ask_user"
                                     arguments = """{"question":"Ready?"}""" }
                           else
                               reply request (request.settings.model + " replied."))
                          |> Task.FromResult

                      do!
                          withService store root respond (fun service ->
                              task {
                                  let make name tools =
                                      service.Host.CreateSession(
                                          { settings root with
                                              model = name
                                              tools = tools }
                                      )
                                      |> ok

                                  let writer = make "writer" (Set.singleton "ask_user")
                                  let tail = make "tail" Set.empty
                                  let firstMembers = [ sessionSpec writer "writer" ]

                                  let! first =
                                      ask service (RoomRequest.Create("First", RoomMode.Mention, firstMembers))

                                  let first = created first

                                  let! second =
                                      ask
                                          service
                                          (RoomRequest.Create(
                                              "Second",
                                              RoomMode.Banter,
                                              firstMembers @ [ sessionSpec tail "tail" ]
                                          ))

                                  let second = created second

                                  let awaitQuestion room =
                                      task {
                                          let pending () =
                                              store.Tasks writer.id
                                              |> List.tryFind (fun current ->
                                                  current.state = TaskState.WaitingForAnswer)

                                          let! _ =
                                              ask service (RoomRequest.Post(room, "@writer", DeliveryIntent.Auto))

                                          do!
                                              eventually 5. "writer is waiting for an answer" (fun () ->
                                                  (pending ()).IsSome)

                                          return (pending ()).Value
                                      }

                                  let! old = awaitQuestion first.room_id
                                  service.Host.Respond(old.id, "yes") |> ok
                                  do! drain service

                                  let detached () =
                                      service.SendChannel(
                                          writer.id,
                                          old.turn,
                                          "#" + first.room_id,
                                          "Detached post",
                                          [ "writer" ]
                                      )

                                  Expect.isError (detached ()) "a settled turn cannot mint a fresh relay"

                                  let! current = awaitQuestion second.room_id

                                  Expect.notEqual
                                      current.turn
                                      old.turn
                                      "the newer assistant owns the current room receipt"

                                  Expect.isError (detached ()) "a detached tool cannot borrow the current room turn"
                                  service.Host.Respond(current.id, "yes") |> ok
                                  do! drain service

                                  let! original = ask service (RoomRequest.History(first.room_id, None))

                                  Expect.sequenceEqual
                                      (history original |> List.map _.content)
                                      [ "@writer"; "writer replied." ]
                                      "the detached call never posted or scheduled a wake"

                                  let! current = ask service (RoomRequest.History(second.room_id, None))

                                  Expect.sequenceEqual
                                      (history current |> List.map _.content)
                                      [ "@writer"; "writer replied."; "tail replied." ]
                                      "the current reply and Banter tail both ran"
                              })
                  })

          testCaseTask
              "a startup delivery reaches approval and room_send yields only after committing its paired result"
          <| fun () ->
              withDirectory "room-approved-yield-" (fun root ->
                  task {
                      use store = Store.Open(Config.storeDirectory root)
                      let config = """{"permissions":{"mode":"ask","ask":["room_send"]}}"""
                      let mutable senderSteps = 0
                      let sendCall = TaskCompletionSource<ToolCall>()

                      let workerStart =
                          TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)

                      let mutable senderReleased = fun () -> false

                      let respond (request: ModelRequest) _ (token: CancellationToken) =
                          task {
                              if request.settings.model = "sender" then
                                  if Interlocked.Increment(&senderSteps) = 1 then
                                      let! call = sendCall.Task.WaitAsync token
                                      return callTool request call
                                  else
                                      return reply request "Unexpected continuation."
                              else
                                  workerStart.SetResult(senderReleased ())
                                  return reply request "Worker reply."
                          }

                      let create name tools =
                          store.CreateSession(
                              { settings root with
                                  model = name
                                  tools = tools },
                              None,
                              None,
                              DateTimeOffset.UtcNow,
                              id = SessionId name
                          )
                          |> ok

                      let sender = create "sender" (Set.singleton ChannelTool.name)
                      let _worker = create "worker" Set.empty
                      let initialPost = "Ask before posting."

                      let room, receipt =
                          use channels = ChannelStore.Open store.Directory
                          let first = ChannelRouting.memberOf "sender" "sender" false
                          let second = ChannelRouting.memberOf "worker" "worker" false

                          let room =
                              channels.Create("approval", "Approval", RoomMode.Banter, [ first; second ], [])
                              |> ok

                          channels.Post(
                              { id = "initial"; digest = "initial" },
                              room.room_id,
                              initialPost,
                              { members = [ first ]
                                serial = true
                                relay = { id = "initial"; remaining = 6 } }
                          )
                          |> ok
                          |> ignore

                          room, (channels.ActiveDeliveries() |> List.exactlyOne |> _.inputId |> MessageId)

                      sendCall.SetResult
                          { id = "post"
                            name = ChannelTool.name
                            arguments =
                              HostJson.serialize
                                  {| target = "#" + room.room_id
                                     message = "Please reply."
                                     wake = [ "worker" ]
                                     wait = true |} }

                      do!
                          withServiceUsing config store root respond (fun service ->
                              task {
                                  senderReleased <-
                                      fun () ->
                                          (service.Host.IsolatedInput sender.id).IsNone
                                          && (store.Path sender.id
                                              |> List.exists (fun stored ->
                                                  match stored.body with
                                                  | MessageBody.Result("post", TaskReply.Finished(Outcome.Returned _)) ->
                                                      true
                                                  | _ -> false))

                                  let pending () =
                                      store.Tasks sender.id
                                      |> List.tryFind (fun task ->
                                          match task.state with
                                          | TaskState.WaitingForPermission _ -> true
                                          | _ -> false)

                                  do! eventually 5. "room_send permission prompt" (fun () -> (pending ()).IsSome)

                                  Expect.isTrue
                                      (store.HasAttachedInput(sender.id, receipt))
                                      "the startup wake attached its original receipt"

                                  let! before = ask service (RoomRequest.History(room.room_id, None))

                                  Expect.sequenceEqual
                                      (history before |> List.map _.content)
                                      [ initialPost ]
                                      "waiting for approval has no published effect"

                                  service.Answer((Option.get (pending ())).id, Approval.Once) |> ok
                                  let! released = workerStart.Task.WaitAsync(TimeSpan.FromSeconds 5.)

                                  Expect.isTrue
                                      released
                                      "the worker starts after the paired tool result and isolated release"

                                  do! drain service

                                  let results =
                                      store.Path sender.id
                                      |> List.choose (fun message ->
                                          match message.body with
                                          | MessageBody.Result("post", TaskReply.Finished(Outcome.Returned parts)) ->
                                              Some(BackendProjection.textOf parts)
                                          | _ -> None)

                                  Expect.stringContains
                                      (List.exactlyOne results)
                                      "Posted to #"
                                      "the approved call is paired"

                                  Expect.equal
                                      (Volatile.Read(&senderSteps))
                                      1
                                      "the sender yields instead of running another step"

                                  let! after = ask service (RoomRequest.History(room.room_id, None))

                                  Expect.sequenceEqual
                                      (history after |> List.map _.content)
                                      [ initialPost; "Please reply."; "Worker reply." ]
                                      "the accepted wake completes"
                              })
                  })

          testCaseTask "a timed-out room_send returns a background handle and later acknowledges delivery"
          <| fun () ->
              withDirectory "room-background-yield-" (fun root ->
                  task {
                      use store = Store.Open(Config.storeDirectory root)
                      use release = new ManualResetEventSlim()

                      let post =
                          { room_id = "room"
                            seq = 1L
                            id = "message"
                            sender_kind = RoomActorKind.Agent
                            member_id = Some "sender"
                            session_id = Some "sender"
                            handle = "sender"
                            content = "Please reply."
                            created_at = 0L }

                      let tool =
                          ChannelTool.create (fun _ _ _ _ _ ->
                              Expect.isTrue (release.Wait(TimeSpan.FromSeconds 5.)) "let the inline wait expire first"

                              Ok(post, true))

                      let tool =
                          { tool with
                              inlineWait = fun _ -> TimeSpan.FromMilliseconds 25. }

                      let mutable steps = 0

                      let continueStep =
                          TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                      let respond request _ _ =
                          if Interlocked.Increment(&steps) = 1 then
                              callTool
                                  request
                                  { id = "post"
                                    name = ChannelTool.name
                                    arguments =
                                      """{"target":"#room","message":"Please reply.","wake":["worker"],"wait":true}""" }
                              |> Task.FromResult
                          else
                              continueStep.TrySetResult() |> ignore
                              Task.FromResult(reply request "Continuing.")

                      use host =
                          new Host(store, HostConfig.defaults (fun _ -> { stream = respond }) [ tool ])

                      let sender =
                          host.CreateSession(
                              { settings root with
                                  tools = Set.singleton ChannelTool.name }
                          )
                          |> ok

                      host.Send(sender.id, [ Part.Text "Post." ]) |> ok |> ignore

                      let taskId =
                          task {
                              do! continueStep.Task.WaitAsync(TimeSpan.FromSeconds 4.)

                              return
                                  store.Path sender.id
                                  |> List.pick (fun message ->
                                      match message.body with
                                      | MessageBody.Result("post", TaskReply.Started(id, _)) -> Some id
                                      | _ -> None)
                          }

                      let! taskId =
                          task {
                              try
                                  return! taskId
                              finally
                                  release.Set()
                          }

                      let! idle = host.WhenIdle(TimeSpan.FromSeconds 5.)
                      Expect.isTrue idle "background delivery completed"

                      match (store.Task taskId |> Option.get).state with
                      | TaskState.Done(Outcome.Returned parts) ->
                          Expect.equal
                              (BackendProjection.textOf parts)
                              "Posted to #room (message message)."
                              "completion reports what the tool committed"
                      | state -> failtestf "Expected successful completion, got %A" state
                  }) ]

let private recoveryTests =
    testList
        "room recovery/unit"
        [ testCaseTask "recovery runs ordinary input before an unattached room wake and the idle watcher stops the host"
          <| fun () ->
              withDirectory "room-ordinary-recovery-" (fun root ->
                  task {
                      let directory = Config.storeDirectory root
                      let session = SessionId "member"
                      let ordinary = "Ordinary input saved before restart."
                      let roomNote = "Room message saved before restart."
                      File.WriteAllText(Path.Combine(root, "config.json"), "{}")

                      let receipt =
                          use store = Store.Open directory
                          use rooms = ChannelStore.Open directory

                          store.CreateSession(settings root, None, None, DateTimeOffset.UtcNow, id = session)
                          |> ok
                          |> ignore

                          store.Queue(
                              session,
                              MessageBody.Input(Source.User, [ Part.Text ordinary ]),
                              DateTimeOffset.UtcNow
                          )
                          |> ok
                          |> ignore

                          let member_ = ChannelRouting.memberOf "member" "writer" false

                          rooms.Create("room", "Review", RoomMode.Mention, [ member_ ], [])
                          |> ok
                          |> ignore

                          let plan =
                              { members = [ member_ ]
                                serial = false
                                relay = { id = "relay"; remaining = 6 } }

                          let post =
                              rooms.Post({ id = "post"; digest = "post" }, "room", roomNote, plan) |> ok

                          let delivery = rooms.ActiveDeliveries() |> List.exactlyOne
                          rooms.SetDispatch(delivery.inputId, Some post.seq)
                          let receipt = MessageId delivery.inputId

                          store.QueueIsolated(
                              session,
                              [ Part.Text "Unattached input" ],
                              DateTimeOffset.UtcNow,
                              receipt = receipt
                          )
                          |> ignore

                          receipt

                      let prompts = ConcurrentQueue<string>()

                      let respond request _ _ =
                          let prompt = input request
                          prompts.Enqueue prompt

                          let answer =
                              if prompt = ordinary then
                                  "Ordinary reply."
                              else
                                  "Room reply."

                          Task.FromResult(reply request answer)

                      let clock = TimeProvider.System
                      let admissions = SocketInput.Admissions()
                      let listening = Task.FromResult(clock.GetTimestamp())
                      use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 8.)

                      let! outcome =
                          AgentBackend.run
                              root
                              (factory [] respond)
                              (Some(clock, TimeSpan.Zero, admissions, listening))
                              ignore
                              (fun _ ->
                                  InProcessTransport.create (fun _ _ token ->
                                      task {
                                          do! Task.Delay(Timeout.InfiniteTimeSpan, token)
                                          return Ok()
                                      }))
                              (fun _ _ -> ())
                              timeout.Token

                      Expect.equal outcome (Ok()) "host exits successfully"
                      Expect.isFalse timeout.IsCancellationRequested "the idle watcher initiated shutdown"
                      Expect.isFalse (admissions.TryAdmit()) "idle shutdown sealed admissions"
                      let prompts = prompts.ToArray()
                      Expect.hasLength prompts 2 "both saved inputs ran exactly once"
                      Expect.equal prompts[0] ordinary "ordinary queued input runs first"
                      Expect.stringContains prompts[1] roomNote "room input uses the recovered timeline"

                      use resumed = Store.Open directory
                      Expect.isTrue (resumed.HasAttachedInput(session, receipt)) "the pending wake keeps its receipt"
                      use rooms = ChannelStore.Open directory
                      Expect.isEmpty (rooms.ActiveDeliveries()) "room deliveries drained"

                      Expect.sequenceEqual
                          (rooms.Read("room", None, [], 16) |> List.map _.content)
                          [ roomNote; "Room reply." ]
                          "room reply committed"
                  })

          testCaseTask "attached delivery does not replay, while untouched input resumes with its stable receipt"
          <| fun () ->
              withDirectory "room-recovery-" (fun root ->
                  task {
                      use store = Store.Open(Config.storeDirectory root)

                      do
                          use agent =
                              ChannelDatabase.connect
                                  SqliteOpenMode.ReadOnly
                                  (Path.Combine(store.Directory, "agent.sqlite"))

                          agent.Open()
                          Expect.equal (scalar agent "PRAGMA user_version;") (box 2L) "the agent schema stays at v2"

                      let create id =
                          store.CreateSession(settings root, None, None, DateTimeOffset.UtcNow, id = SessionId id)
                          |> ok

                      let attached, tail, pending = create "attached", create "tail", create "pending"

                      let first, second, stable =
                          use rooms = ChannelStore.Open store.Directory

                          let add id sessions =
                              let members =
                                  sessions
                                  |> List.map (fun (session: Session) ->
                                      let id = BackendProjection.sessionText session.id
                                      ChannelRouting.memberOf id id false)

                              let room = rooms.Create(id, id, RoomMode.Banter, members, []) |> ok

                              let plan =
                                  { members = members
                                    serial = true
                                    relay = { id = id; remaining = 6 } }

                              let posted =
                                  rooms.Post({ id = "post-" + id; digest = "post" }, id, "hello", plan) |> ok

                              let delivery = rooms.ActiveDeliveries() |> List.find (fun d -> d.roomId = id)
                              rooms.SetDispatch(delivery.inputId, Some posted.seq)
                              room, delivery, posted.seq

                          let first, wasAttached, firstSeq = add "first" [ attached; tail ]
                          let second, wasPending, _ = add "second" [ pending ]

                          for session, delivery in [ attached, wasAttached; pending, wasPending ] do
                              store.QueueIsolated(
                                  session.id,
                                  [ Part.Text "before restart" ],
                                  DateTimeOffset.UtcNow,
                                  receipt = MessageId delivery.inputId
                              )
                              |> ignore

                          store.AttachQueued(attached.id, isolated = MessageId wasAttached.inputId)
                          |> ignore

                          Expect.isTrue
                              (store.HasAttachedInput(attached.id, MessageId wasAttached.inputId))
                              "stable ID is attached"

                          first, (second, firstSeq), MessageId wasPending.inputId

                      let second, firstSeq = second
                      let requests = ConcurrentQueue<string>()

                      let respond request _ _ =
                          requests.Enqueue(input request)
                          Task.FromResult(reply request "Recovered safely.")

                      do!
                          withService store root respond (fun service ->
                              task {
                                  do! drain service
                                  Expect.hasLength requests 1 "only unattached work runs after restart"

                                  Expect.isTrue
                                      (store.HasAttachedInput(pending.id, stable))
                                      "unattached delivery reuses its MessageId"

                                  use channels = ChannelStore.Open store.Directory
                                  let unseen = channels.Unread(first.room_id, first.members.Head.member_id, 16)

                                  Expect.isTrue
                                      (unseen |> List.forall (fun message -> message.seq > firstSeq))
                                      "recovery advances the internal watermark past the attached message"

                                  let! timeline = ask service (RoomRequest.History(first.room_id, None))

                                  Expect.stringContains
                                      (history timeline |> List.item 1 |> _.content)
                                      "interrupted"
                                      "uncertain attempt is recorded"

                                  let! timeline = ask service (RoomRequest.History(second.room_id, None))

                                  Expect.equal
                                      ((history timeline) |> List.last |> _.content)
                                      "Recovered safely."
                                      "unattached work completes"
                              })
                  }) ]

let tests =
    testList
        "collaboration"
        [ profileTests
          profileServiceTests
          wireTests
          migrations
          indexTests
          creationTests
          turnTests
          routingTests
          toolTests
          recoveryTests ]
