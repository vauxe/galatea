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

let private settings root =
    {
        providerProfile = None
        instructions = None
        model = ""
        effort = None
        workspace = Galatea.Agent.Workspace.Dir(root, Galatea.Agent.WorkspaceAccess.ReadWrite)
        profile = None
        rawPrompt = false
        tools = Set.empty
        mode = PermissionMode.Ask
    }

let private profile name body : Profile =
    {
        name = name
        display_name = Some "编辑 🧭"
        provider = None
        model = Some name
        reasoning_effort = None
        permission_mode = Some SessionPermissionMode.Ask
        tools = Some []
        raw_prompt = Some false
        system_prompt = body
    }

let private profileTests =
    testList
        "profiles/unit"
        [
            testCase "YAML CRUD preserves exact Markdown and hot-reads external edits"
            <| fun () ->
                withDirectorySync "roles-" (fun root ->
                    let first =
                        { profile "editor" " \r\n# 编辑\n\n---\n" with
                            permission_mode = Some SessionPermissionMode.Plan
                        }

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
                        [
                            "../editor"
                            "/tmp/editor"
                            "a.b"
                            "a b"
                            "all"
                            "Editor"
                            "editor\n"
                            "a\\b"
                            String('a', 65)
                        ] do
                        Expect.isError (Profiles.get root name) "unsafe get"
                        Expect.isError (Profiles.save root (profile name "body")) "unsafe save"
                        Expect.isError (Profiles.delete root name) "unsafe delete"

                    for raw in
                        [
                            "no frontmatter"
                            "---\nname: other\n---\n"
                            "---\nname: editor\nname: editor\n---\n"
                            "---\nname: editor\npermission_mode: unknown\n---\n"
                            "---\nname: editor\ntools: read\n---\n"
                            "---\nname: editor\ntools: [read, read]\n---\n"
                            "---\nname: editor\nraw_prompt: yes\n---\n"
                            "---\nname: editor\nsystem_prompt: inline\n---\n"
                            "---\nname: editor\n---\n" + String('x', 65_537)
                        ] do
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

                    let text = "Speak candidly. \r\n"

                    let styled =
                        AgentInstructions.build
                            root
                            { settings work with
                                profile = Some "editor"
                                instructions = Some text
                            }
                            (set [ "read" ])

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
                            { settings work with
                                rawPrompt = true
                                instructions = Some text
                            }
                            (set [ "read"; "shell" ])

                    Expect.equal raw text "bare prompt skips all other text"

                    let ordinary =
                        AgentInstructions.build
                            root
                            { settings work with
                                instructions = Some text
                            }
                            Set.empty

                    Expect.stringStarts ordinary "You are Galatea" "legacy default persona"
                    Expect.stringContains ordinary ("Session instructions:\n" + text) "legacy additive instructions"

                )
        ]

let private factory tools responder : ServiceFactory =
    fun _ _ _ ->
        Task.FromResult(
            Ok
                {
                    model = fun _ _ -> { stream = responder }
                    availableModels = fun _ _ -> Task.FromResult(Ok [])
                    toolSnapshot = { adapters = tools; shell = None }
                    stop = fun _ _ _ -> Task.FromResult(Ok())
                    liveTools = None
                    fileTracker = FileTracker()
                    notices = []
                    close = fun () -> Task.CompletedTask
                }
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
            AgentService.Open(root, configuration, store, transport, configure services)

        body service transport)

let private withProfileService body = withProfileServiceUsing id body

let private profileServiceTests =
    testList
        "profile service/unit"
        [
            testCase "fork holds exclusive Session access before creating its destination"
            <| fun () ->
                withProfileService (fun service _ ->
                    let settings: Settings =
                        {
                            providerProfile = None
                            instructions = None
                            model = ""
                            effort = None
                            workspace =
                                Galatea.Agent.Workspace.Dir(service.Directory, Galatea.Agent.WorkspaceAccess.ReadWrite)
                            profile = None
                            rawPrompt = false
                            tools = set [ "mounted" ]
                            mode = PermissionMode.Ask
                        }

                    let source = service.Host.CreateSession(settings) |> ok

                    service.Store.ActivateTools(source.id, [ "mounted"; "deselected" ])
                    |> ok
                    |> ignore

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
                        (service.Store.Session(Selectors.session "exclusive-fork")).Value.activatedTools
                        (Set.singleton "mounted")
                        "fork inherits selected activations"

                    Expect.equal
                        (service.Store.Path(Selectors.session "exclusive-fork") |> List.map _.body)
                        (service.Store.Path source.id |> List.map _.body)
                        "the completed destination has its entire history")

            testCase "forking a child preserves its own profile and raw prompt mode"
            <| fun () ->
                withProfileService (fun service _ ->
                    let settings: Settings =
                        {
                            providerProfile = None
                            instructions = Some "literal prompt"
                            model = ""
                            effort = None
                            workspace =
                                Galatea.Agent.Workspace.Dir(service.Directory, Galatea.Agent.WorkspaceAccess.ReadWrite)
                            profile = None
                            rawPrompt = false
                            tools = Set.empty
                            mode = PermissionMode.Ask
                        }

                    let create, _ =
                        service.PrepareRootSession(
                            settings,
                            SessionId "profile-root",
                            "profile-root",
                            None,
                            (fun _ -> failtest "fresh root")
                        )

                    let root = create () |> ok

                    let child =
                        service.Store.CreateSession(
                            { settings with
                                profile = Some "reviewer"
                                rawPrompt = true
                            },
                            Some root.id,
                            None,
                            DateTimeOffset.UtcNow,
                            ?origin = originFor service.Store (Some root.id)
                        )
                        |> ok

                    service.Store.Append(
                        child.id,
                        MessageBody.Input(Source.User, [ Part.Text "kept" ]),
                        DateTimeOffset.UtcNow
                    )
                    |> ignore

                    Expect.isNone root.settings.profile "parent has independent settings"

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
                        (fork.settings.profile, fork.settings.rawPrompt)
                        (Some "reviewer", true)
                        "fork keeps the effective root profile and raw mode"

                    Expect.equal fork.settings.instructions settings.instructions "fork keeps the inherited prompt")

            testCase "fork failures roll back copied files and history before publishing"
            <| fun () ->
                for fault in [ "copy"; "append" ] do
                    withProfileService (fun service _ ->
                        let settings: Settings =
                            {
                                providerProfile = None
                                instructions = None
                                model = ""
                                effort = None
                                workspace =
                                    Galatea.Agent.Workspace.Dir(
                                        service.Directory,
                                        Galatea.Agent.WorkspaceAccess.ReadWrite
                                    )
                                profile = None
                                rawPrompt = false
                                tools = Set.empty
                                mode = PermissionMode.Ask
                            }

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
                                + Path.Combine(service.Store.Directory, "galatea.sqlite")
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

            testCaseTask "service shutdown retains Group and session locks until slow workers finish"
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
                            {
                                spec =
                                    {
                                        name = "slow"
                                        description = "fixture"
                                        schema = "{}"
                                    }
                                source = ToolSource.Local "fixture"
                                kind = ToolKind.Read
                                inlineWait = fun _ -> TimeSpan.Zero
                                target = fun _ _ -> Ok(Target.Path root)
                                run =
                                    fun context _ token ->
                                        task {
                                            use _registration =
                                                token.Register(fun () -> canceled.TrySetResult() |> ignore)

                                            entered.SetResult()
                                            do! release.Task
                                            let service = owner.Value
                                            service.Store.Session context.session |> ignore
                                            service.ChangeSession(ignore) |> ignore
                                            checkedResources <- true
                                            return ToolResult.ofOutcome (Outcome.Returned [])
                                        }
                            }

                        let mutable requests = 0

                        let responder (_: ModelRequest) _ _ =
                            let calls =
                                if Interlocked.Increment(&requests) = 1 then
                                    [
                                        {
                                            id = "slow"
                                            name = "slow"
                                            arguments = "{}"
                                        }
                                    ]
                                else
                                    []

                            Task.FromResult(
                                Ok
                                    {
                                        model = ""
                                        parts = [ Part.Text "fixture" ]
                                        calls = calls
                                        reasoning = None
                                        native = None
                                        usage = Usage.zero
                                        stop =
                                            if calls.IsEmpty then
                                                StopReason.Natural
                                            else
                                                StopReason.ToolUse
                                    }
                            )

                        let! services = factory [ tool ] responder root configuration CancellationToken.None

                        let service =
                            AgentService.Open(
                                root,
                                configuration,
                                store,
                                transport,
                                services |> ok,
                                shutdownDrainWait = TimeSpan.FromMilliseconds 100.
                            )

                        owner <- Some service

                        let settings: Settings =
                            {
                                providerProfile = None
                                instructions = None
                                model = ""
                                effort = None
                                workspace = Galatea.Agent.Workspace.Dir(root, Galatea.Agent.WorkspaceAccess.ReadWrite)
                                profile = None
                                rawPrompt = false
                                tools = Set.singleton "slow"
                                mode = PermissionMode.Ask
                            }

                        let session = service.Host.CreateSession(settings) |> ok
                        service.Host.Send(session.id, [ Part.Text "start" ]) |> ok |> ignore
                        do! entered.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                        let closing = (service :> IAsyncDisposable).DisposeAsync().AsTask()

                        try
                            do! canceled.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                            let! early = Task.WhenAny(closing, Task.Delay(TimeSpan.FromMilliseconds 200.))

                            Expect.isFalse
                                (obj.ReferenceEquals(early, closing))
                                "the bounded Host wait cannot dispose worker dependencies"
                        finally
                            release.TrySetResult() |> ignore

                        do! closing.WaitAsync(TimeSpan.FromSeconds 5.)
                        Expect.isTrue checkedResources "the late worker used live Group storage and session locks"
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
                            {
                                snapshot = fun () -> { adapters = []; shell = None }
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
                                close = fun () -> Task.CompletedTask
                            }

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
                                    [
                                        ProfileRequest.Save role
                                        ProfileRequest.List
                                        ProfileRequest.Get role.name
                                        ProfileRequest.Delete role.name
                                        ProfileRequest.List
                                    ]
                                    |> List.map (service.ProfileRequest >> ok))

                            Expect.isTrue
                                (request.Wait(TimeSpan.FromSeconds 3.))
                                "profile requests do not wait for publication"

                            request.Result)

                    Expect.equal
                        replies
                        [
                            ProfileReply.Saved role
                            ProfileReply.Listed [ role.name ]
                            ProfileReply.Found role
                            ProfileReply.Deleted role.name
                            ProfileReply.Listed []
                        ]
                        "profile CRUD preserves the existing replies")
        ]

let private inlineSpec handle =
    {
        handle = handle
        role_prompt = Some("Play " + handle + ".")
        profile = None
        workspace = GroupWorkspace.None
        is_coordinator = false
        workdir = None
        provider = None
        model = None
        reasoning_effort = None
    }

let private requestId () = Guid.NewGuid().ToString("N")

let private groupRequest (service: AgentService) id operation =
    task {
        match! AgentRequests.handle service (Request.Group(id, operation)) CancellationToken.None with
        | Ok(Notification.Group(_, reply)) -> return Ok reply
        | Ok(Notification.Problem problem) -> return Error problem.text
        | Ok other -> return failtestf "Unexpected notification %A" other
        | Error problem -> return Error problem
    }

let private ask service operation =
    task {
        let! reply = groupRequest service (requestId ()) operation
        return ok reply
    }

let private created =
    function
    | GroupReply.Saved snapshot -> snapshot
    | other -> failtestf "Expected Saved, got %A" other

let private found =
    function
    | GroupReply.Subscribed(Some snapshot) -> snapshot
    | other -> failtestf "Expected Subscribed, got %A" other

let private posted =
    function
    | GroupReply.Posted post -> post
    | other -> failtestf "Expected Posted, got %A" other

let private history =
    function
    | GroupReply.History page -> page.messages
    | other -> failtestf "Expected History, got %A" other

let private sessionSpec (session: Session) handle =
    GroupMemberSpec.ExistingSession(BackendProjection.sessionText session.id, Some handle, false)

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
        {
            model = request.settings.model
            parts = [ Part.Text text ]
            calls = []
            reasoning = None
            native = None
            usage = Usage.zero
            stop = StopReason.Natural
        }

let private callTool request call =
    reply request ""
    |> Result.map (fun turn ->
        { turn with
            parts = []
            calls = [ call ]
            stop = StopReason.ToolUse
        })

let private withServiceUsing configText (store: Store) root responder body =
    task {
        let config = Config.parse configText |> ok
        File.WriteAllText(Path.Combine(root, "config.json"), configText)
        let configuration = ClientSettings.State(root, config)
        use transport = InProcessTransport.create (fun _ _ _ -> Task.FromResult(Ok()))
        let! services = factory [] responder root configuration CancellationToken.None

        use service = AgentService.Open(root, configuration, store, transport, ok services)

        return! body service
    }

let private withService store root responder body =
    withServiceUsing "{}" store root responder body

let private drain (service: AgentService) =
    eventually 5. "Host and routing both drain" (fun () -> service.TrySealIfDrained(fun () -> true))

let private expectWirePage reply =
    let notification = Notification.Group("page", reply)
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
        "group wire/unit"
        [
            testCase "group requests and new notifications round-trip"
            <| fun () ->
                let member_ = GroupMemberSpec.InlineAgent(inlineSpec "writer")

                let operations =
                    [
                        GroupRequest.List None
                        GroupRequest.List(Some "0:next")
                        GroupRequest.Create(
                            "Round table",

                            [ member_; GroupMemberSpec.ExistingSession("root", None, false) ]
                        )
                        GroupRequest.Edit(
                            "group",
                            {
                                title = Some "Draft"
                                clear_coordinator = false
                                archived = None
                                additions = []
                                members = []
                            }
                        )
                        GroupRequest.Delete "group"
                        GroupRequest.Post("group", "@writer", Galatea.Protocol.GroupDispatch.NoteOnly)
                        GroupRequest.Post(
                            "group",
                            "hello",
                            Galatea.Protocol.GroupDispatch.All Galatea.Protocol.GroupOrder.Parallel
                        )
                        GroupRequest.Continue "group"
                        GroupRequest.History("group", Some 42L)
                        GroupRequest.Subscribe None
                    ]

                for operation in operations do
                    let request = Request.Group("req", operation)
                    let encoded = ClientProtocol.encode request
                    Expect.equal (Protocol.decode ClientLimits.maxObjectUtf8Bytes encoded) (Ok request) "group request"

                for notification in
                    [
                        Notification.GroupDeleted "group"
                        Notification.GroupDelta("group", "root", "writer", "chunk")
                    ] do
                    Expect.equal
                        (Protocol.encode notification
                         |> ClientProtocol.decode ClientLimits.maxObjectUtf8Bytes)
                        (Ok notification)
                        "group notification"

            testCase "group list pages fit the wire and retain every handle across oversized groups"
            <| fun () ->
                let rows =
                    [
                        for i in 1..3500 ->
                            {
                                coordinator = None
                                group_id = string (10000 + i)
                                title = String('界', 80)

                                archived = false
                                handles =
                                    if i = 1 then
                                        [ for n in 1..18000 -> string n + String('a', 58) ]
                                    else
                                        []
                                updated_at = 1L
                            }
                    ]

                let load start inclusive =
                    rows
                    |> List.filter (fun row -> row.group_id > start || (inclusive && row.group_id = start))
                    |> List.truncate 128

                let rec collect cursor =
                    match GroupListing.page cursor load |> ok with
                    | GroupReply.Listed(page, next) as reply ->
                        let notification = Notification.Group("page", reply)
                        let line = Protocol.encode notification
                        Expect.isLessThan (System.Text.Encoding.UTF8.GetByteCount line) 1048576 "complete frame fits"
                        Expect.equal (ClientProtocol.decode 1048576 line) (Ok notification) "page decodes"
                        Expect.isNonEmpty page "pages make progress"

                        page
                        @ (match next with
                           | None -> []
                           | Some _ -> collect next)
                    | _ -> failtest "expected list"

                let pages = collect None

                Expect.equal
                    (pages |> List.distinctBy _.group_id |> List.map _.group_id)
                    (rows |> List.map (fun (row: GroupSummary) -> row.group_id))
                    "all groups"

                Expect.equal (pages |> List.collect _.handles) rows.Head.handles "all handles"

            testCase "group member wire snapshots omit storage and inactive turn fields"
            <| fun () ->
                use document =
                    System.Text.Json.JsonDocument.Parse(
                        """{"session_id":"root","handle":"reviewer","is_coordinator":false,"workspace":"dir_rw","muted":false,"pending_wakes":0}"""
                    )

                let member_ = HostJson.decode<GroupMember> document.RootElement |> ok
                Expect.isNone member_.turn_active "stored members never imply group turn ownership"
                Expect.isNone member_.question "stored members never imply a pending question"

                use encoded = System.Text.Json.JsonDocument.Parse(HostJson.serialize member_)
                let fields = encoded.RootElement.EnumerateObject() |> Seq.map _.Name |> Set.ofSeq
                Expect.isFalse (fields.Contains "last_seen_seq") "delivery watermark stays internal"
                Expect.isFalse (fields.Contains "joined_at") "join timestamp stays internal"

            testCase "a nested contract error identifies the field on the second group member"
            <| fun () ->
                let raw =
                    """{"kind":"group","id":"x","operation":"create","title":"A","members":[
                      {"kind":"existing_session","session_id":"first","is_coordinator":false},
                      {"kind":"inline_agent","spec":{"handle":"second","is_coordinator":false,"workspace":"none","model":null}}]}"""

                Expect.equal
                    (Protocol.decode ClientLimits.maxObjectUtf8Bytes raw |> Result.mapError _.text)
                    (Error "$.members[1].spec.model cannot be null")
                    "the protocol preserves the index and union field"

            testCase "strict decoding rejects obsolete operations, fields and invalid inline specs"
            <| fun () ->
                let decode = Protocol.decode ClientLimits.maxObjectUtf8Bytes

                for raw in
                    [
                        """{"kind":"channel","id":"x","operation":"list"}"""
                        """{"kind":"group","id":"x","operation":"create","title":"A","mode":"dm","members":[]}"""
                        """{"kind":"group","id":"x","operation":"create","title":"A","mode":"mention","members":[],"ttl_budget":6}"""
                        """{"kind":"group","id":"x","operation":"create","title":"A","mode":"mention","members":[{"kind":"human","handle":"user"}]}"""
                        """{"kind":"group","id":"x","operation":"post","group_id":"r","handle":"user","content":"hi","delivery":{"kind":"note_only"}}"""
                        """{"kind":"group","id":"x","operation":"post","group_id":"r","content":"hi","mentions":[],"delivery":{"kind":"note_only"}}"""
                        """{"kind":"group","id":"x","operation":"post","group_id":"r","content":"hi","delivery":{"kind":"wake","member_ids":["same","same"]}}"""
                        """{"kind":"group","id":"x","operation":"post","group_id":"r","content":"hi","delivery":{"kind":"wake","member_ids":[]}}"""
                        """{"kind":"group","id":"x","operation":"trigger","group_id":"r","handle":"writer"}"""
                        """{"kind":"group","id":"x","operation":"update","group_id":"r","expected_revision":0}"""
                        """{"kind":"group","id":"x","operation":"update","group_id":"r","expected_revision":0,"title":null,"mode":null,"archived":null}"""
                        """{"kind":"group","id":"x","operation":"delete","group_id":"r","expected_revision":-1}"""
                        """{"kind":"group","id":"x","operation":"delete","group_id":"r","expected_revision":9223372036854775808}"""
                        """{"kind":"group","id":"x","operation":"list","page_size":16}"""
                        """{"kind":"group","id":"x","operation":"post","group_id":"r","content":"post","delivery":"wake"}"""
                        """{"kind":"group","id":"x","operation":"history","group_id":"r","after":-1}"""
                        """{"kind":"group","id":"x","operation":"history","group_id":"r","after":9223372036854775808}"""
                    ] do
                    Expect.isError (decode raw) raw

                let inlineMember spec =
                    """{"kind":"group","id":"x","operation":"create","title":"A","members":[{"kind":"inline_agent","spec":"""
                    + spec
                    + """}]}"""

                for spec in
                    [
                        """{"handle":"all","is_coordinator":false,"workspace":"none"}"""
                        """{"handle":"a","is_coordinator":false,"workspace":"dir_rw"}"""
                        """{"handle":"a","is_coordinator":false,"workspace":"dir_rw","workdir":"relative"}"""
                        """{"handle":"a","is_coordinator":false,"workspace":"none","model":null}"""
                        """{"handle":"a","is_coordinator":false,"workspace":"none","reasoning_effort":" "}"""
                        """{"handle":"a","is_coordinator":false,"workspace":"none","reasoning_effort":false}"""
                        """{"handle":"a","is_coordinator":false,"workspace":"none","unexpected":true}"""
                    ] do
                    Expect.isError (decode (inlineMember spec)) spec

                let create =
                    Request.Group(
                        "x",
                        GroupRequest.Create(
                            "Coding",

                            [
                                GroupMemberSpec.InlineAgent
                                    { inlineSpec "writer" with
                                        workspace = GroupWorkspace.DirRw
                                        role_prompt = None
                                        reasoning_effort = Some None
                                        is_coordinator = false
                                        workdir = Some(Path.Combine(Path.GetTempPath(), requestId ()))
                                    }
                            ]
                        )
                    )

                Expect.equal (decode (ClientProtocol.encode create)) (Ok create) "existence is checked by the backend"

                let invalidNotice =
                    """{"kind":"group_message","group_id":"r","handle":"x","message":{"group_id":"r","seq":1,"id":"m","sender_kind":"human","handle":"x","content":"hi","created_at":0}}"""

                Expect.isError (ClientProtocol.decode ClientLimits.maxObjectUtf8Bytes invalidNotice) "old actor"
        ]

let private patch =
    {
        title = None
        clear_coordinator = false
        archived = None
        additions = []
        members = []
    }

let private creationTests =
    testList
        "group creation/unit"
        [
            testCaseTask "group edits merge disjoint patches and validate removed members"
            <| fun () ->
                withDirectory "group-atomic-edit-" (fun root ->
                    task {
                        use store = Store.Open(Config.storeDirectory root)

                        do!
                            withService store root (fun _ _ _ -> failtest "editing does not wake work") (fun service ->
                                task {
                                    let a = service.Host.CreateSession(settings root) |> ok
                                    let b = service.Host.CreateSession(settings root) |> ok

                                    let! opened =
                                        ask service (GroupRequest.Create("Before", [ sessionSpec a "alpha" ]))

                                    let group = created opened
                                    let memberId = group.members.Head.session_id

                                    let change fields =
                                        GroupRequest.Edit(group.group_id, fields)

                                    let! _ =
                                        Task.WhenAll(
                                            ask service (change { patch with title = Some "After" }),
                                            ask
                                                service
                                                (change
                                                    { patch with
                                                        clear_coordinator = true
                                                        additions = [ sessionSpec b "bravo" ]
                                                    })
                                        )

                                    let! current = ask service (GroupRequest.Subscribe(Some group.group_id))
                                    let current = found current
                                    Expect.equal current.title "After" "disjoint title survives"


                                    Expect.sequenceEqual
                                        (List.map (fun (m: GroupMember) -> m.handle) current.members)
                                        [ "alpha"; "bravo" ]
                                        "addition survives"

                                    let! latest =
                                        ask
                                            service
                                            (change
                                                { patch with
                                                    title = Some "Latest"
                                                    members = [ GroupMemberEdit.Remove memberId ]
                                                })

                                    Expect.equal (created latest).title "Latest" "last shared-field write wins"

                                    let! refused =
                                        groupRequest
                                            service
                                            "stale"
                                            (change
                                                { patch with
                                                    title = Some "Refused"
                                                    members = [ GroupMemberEdit.SetMuted(memberId, true) ]
                                                })

                                    Expect.isError refused "removed member cannot be edited"
                                    let! current = ask service (GroupRequest.Subscribe(Some group.group_id))
                                    Expect.equal (found current).title "Latest" "refusal does not apply other fields"
                                })
                    })

            testCaseTask "invalid inline member leaves no Group or provisional Session"
            <| fun () ->
                withDirectory "group-atomic-create-" (fun root ->
                    task {
                        use store = Store.Open(Config.storeDirectory root)

                        do!
                            withService store root (fun req _ _ -> Task.FromResult(reply req "idle")) (fun service ->
                                task {
                                    let specs =
                                        [
                                            GroupMemberSpec.InlineAgent(inlineSpec "first")
                                            GroupMemberSpec.ExistingSession("absent", Some "missing", false)
                                        ]

                                    let! refused =
                                        groupRequest service "invalid" (GroupRequest.Create("Atomic", specs))

                                    Expect.isError refused "unavailable existing member"
                                    Expect.isEmpty (store.ListGroups()) "no group published"
                                    Expect.isEmpty (store.Sessions()) "no provisional child"
                                })
                    })

            testCaseTask "members without a workspace can bind group tools and retain their raw prompt"
            <| fun () ->
                withDirectory "group-chat-only-" (fun root ->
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
                                            role_prompt = Some prompt
                                        }

                                    let! opened =
                                        ask
                                            service
                                            (GroupRequest.Create(
                                                "Studio",

                                                [ GroupMemberSpec.InlineAgent spec ]
                                            ))

                                    let group = created opened
                                    let session = group.members.Head.session_id

                                    let command request =
                                        AgentRequests.handle service request CancellationToken.None

                                    let change =
                                        { BindingRequest.empty with
                                            tools = Some [ "group_read" ]
                                        }

                                    let! bound =
                                        command (Request.Control("bind-tools", ControlRequest.Bind(session, change)))

                                    Expect.isOk bound "members may select group_read"

                                    let! _ =
                                        ask
                                            service
                                            (GroupRequest.Post(
                                                group.group_id,
                                                "@writer",
                                                Galatea.Protocol.GroupDispatch.All
                                                    Galatea.Protocol.GroupOrder.Parallel
                                            ))

                                    do! drain service
                                    let request = Seq.exactlyOne requests

                                    Expect.equal
                                        request.settings.mode
                                        PermissionMode.Plan
                                        "the member is in Plan mode"

                                    Expect.equal
                                        (List.map (fun (spec: ToolSpec) -> spec.name) request.tools)
                                        [ "group_post"; "group_read" ]
                                        "live membership grants both member tools and excludes coordinator management"

                                    Expect.stringContains
                                        request.instructions
                                        (prompt.Trim())
                                        "the persona accompanies the default operating instructions"

                                    Expect.isFalse
                                        request.settings.rawPrompt
                                        "chat-only uses the ordinary prompt default"
                                })
                    })

        ]

let private routingTests =
    testList
        "group routing/unit"
        [
            testCaseTask "sixteen maximal escaped approvals fit in group subscription and update frames"
            <| fun () ->
                withDirectory "group-question-budget-" (fun root ->
                    task {
                        use store = Store.Open(Config.storeDirectory root)
                        let config = """{"permissions":{"mode":"ask","ask":["group_post"]}}"""

                        let arguments =
                            "{\"message\":\"" + String('<', ClientLimits.maxQuestionUtf8Bytes) + "\"}"

                        let respond request _ _ =
                            callTool
                                request
                                {
                                    id = "approval"
                                    name = BuiltInTool.GroupPost
                                    arguments = arguments
                                }
                            |> Task.FromResult

                        do!
                            withServiceUsing config store root respond (fun service ->
                                task {
                                    let sessions =
                                        [
                                            for i in 1..17 ->
                                                let session =
                                                    service.Host.CreateSession(
                                                        { settings root with
                                                            tools = Set.singleton BuiltInTool.GroupPost
                                                        }
                                                    )
                                                    |> ok

                                                session, sessionSpec session $"worker%d{i}"
                                        ]

                                    let! opened =
                                        ask service (GroupRequest.Create("Approvals", List.map snd sessions))

                                    let group = created opened

                                    let! _ =
                                        ask
                                            service
                                            (GroupRequest.Post(
                                                group.group_id,
                                                "@all",
                                                Galatea.Protocol.GroupDispatch.All
                                                    Galatea.Protocol.GroupOrder.Parallel
                                            ))

                                    let current () =
                                        service.GroupRequest(
                                            "subscribe",
                                            GroupRequest.Subscribe(Some group.group_id),
                                            (fun _ -> failtest "read only")
                                        )
                                        |> ok
                                        |> found

                                    do!
                                        eventually 5. "all group approvals appear" (fun () ->
                                            (current ()).members
                                            |> List.forall (fun member_ -> member_.question.IsSome))

                                    let projected = current ()

                                    let full =
                                        { projected with
                                            members =
                                                List.map2
                                                    (fun ((session: Session), _) (member_: GroupMember) ->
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
                                                            question = Some question
                                                        })
                                                    sessions
                                                    projected.members
                                        }

                                    Expect.isGreaterThan
                                        (Notification.GroupUpdated full
                                         |> Protocol.encode
                                         |> Encoding.UTF8.GetByteCount)
                                        ClientLimits.maxObjectUtf8Bytes
                                        "the original approvals would exceed the wire limit"

                                    for notification in
                                        [
                                            Notification.Group("subscribe", GroupReply.Subscribed(Some projected))
                                            Notification.GroupUpdated projected
                                        ] do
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

            testCaseTask "escaped history pages stay within one wire line and synchronize all messages"
            <| fun () ->
                withDirectory "group-history-bytes-" (fun root ->
                    task {
                        use store = Store.Open(Config.storeDirectory root)

                        do!
                            withService store root (fun _ _ _ -> failtest "notes do not wake members") (fun service ->
                                task {
                                    let! opened = ask service (GroupRequest.Create("History", []))
                                    let group = (created opened).group_id
                                    let expected = ResizeArray<GroupMessage>()

                                    for index in 1 .. (2 * GroupLimits.historyPageSize) do
                                        let content =
                                            String('\u0001', int GroupLimits.maximumContentBytes - 1)
                                            + string (char (64 + index))

                                        let! reply =
                                            ask
                                                service
                                                (GroupRequest.Post(
                                                    group,
                                                    content,
                                                    Galatea.Protocol.GroupDispatch.NoteOnly
                                                ))

                                        expected.Add(posted reply)

                                    let messages = ResizeArray<GroupMessage>()
                                    let mutable after = None
                                    let mutable more = true

                                    while more do
                                        let! reply = ask service (GroupRequest.History(group, after))

                                        expectWirePage reply

                                        match reply with
                                        | GroupReply.History page ->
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

            testCaseTask "group wakes use each coding member’s bound sandbox workspace"
            <| fun () ->
                withDirectory "group-workdirs-" (fun root ->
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
                                        GroupMemberSpec.InlineAgent
                                            { inlineSpec handle with
                                                workspace = GroupWorkspace.DirRw
                                                is_coordinator = false
                                                workdir = Some workdir
                                            }

                                    let! opened =
                                        ask
                                            service
                                            (GroupRequest.Create(
                                                "Hubs",

                                                [ coding "alpha" alpha; coding "beta" beta ]
                                            ))

                                    let group = created opened

                                    let! _ =
                                        ask
                                            service
                                            (GroupRequest.Post(
                                                group.group_id,
                                                "@all",
                                                Galatea.Protocol.GroupDispatch.All
                                                    Galatea.Protocol.GroupOrder.Parallel
                                            ))

                                    do! drain service

                                    Expect.sequenceEqual
                                        (requests
                                         |> Seq.map (fun request -> request.settings.directory.Value)
                                         |> Seq.sort)
                                        ([ alpha; beta ] |> List.sort)
                                        "each isolated wake uses its own Session settings"

                                    for request in requests do
                                        let own = request.settings.directory.Value
                                        let other = if own = alpha then beta else alpha

                                        let policy =
                                            Sandbox.policy
                                                (ShellAccess.Workspace NetworkAccess.Offline)
                                                data
                                                own
                                                temp
                                                (None, [])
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

        ]

let private ordering =
    testCaseTask "parallel and serial posts and Continue share one history"
    <| fun () ->
        withDirectory "mixed-order" (fun directory ->
            task {
                use store = Store.Open(Config.storeDirectory directory)

                do!
                    withService store directory (fun req _ _ -> Task.FromResult(reply req "done")) (fun service ->
                        task {
                            let! opened =
                                ask
                                    service
                                    (GroupRequest.Create(
                                        "Mixed",
                                        [ "first"; "second" ] |> List.map (inlineSpec >> GroupMemberSpec.InlineAgent)
                                    ))

                            let gid = (created opened).group_id

                            let post text order =
                                task {
                                    let! _ =
                                        ask
                                            service
                                            (GroupRequest.Post(gid, text, Galatea.Protocol.GroupDispatch.All order))

                                    do! drain service
                                }

                            do! post "together" Galatea.Protocol.GroupOrder.Parallel
                            do! post "in order" Galatea.Protocol.GroupOrder.Serial
                            let! _ = ask service (GroupRequest.Continue gid)
                            do! drain service
                            let! page = ask service (GroupRequest.History(gid, None))
                            let rows = history page

                            Expect.equal
                                (rows |> List.skip 4 |> List.map _.handle)
                                [ "first"; "second"; "first" ]
                                "serial order and next speaker"

                            Expect.equal
                                (rows |> List.skip 1 |> List.take 2 |> List.map _.handle |> Set.ofList)
                                (set [ "first"; "second" ])
                                "both parallel recipients respond"
                        })
            })

let private admission =
    testCaseTask "member inspection, print admission, coordinator availability and standalone resumption"
    <| fun () ->
        withDirectory "group-admission" (fun directory ->
            task {
                use store = Store.Open(Config.storeDirectory directory)

                do!
                    withService store directory (fun req _ _ -> Task.FromResult(reply req "done")) (fun service ->
                        task {
                            let a = service.Host.CreateSession(settings directory) |> ok
                            let b = service.Host.CreateSession(settings directory) |> ok
                            let sid = BackendProjection.sessionText a.id

                            let! opened =
                                ask
                                    service
                                    (GroupRequest.Create(
                                        "Roster",
                                        [
                                            GroupMemberSpec.ExistingSession(sid, Some "lead", true)
                                            sessionSpec b "other"
                                        ]
                                    ))

                            let gid = (created opened).group_id

                            let direct requireIdle =
                                AgentRequests.handle
                                    service
                                    (Request.Message
                                        {
                                            id = requestId ()
                                            target = MessageTarget.Session sid
                                            text = "private"
                                            attachments = []
                                            context_only = false
                                            require_idle = requireIdle
                                            idle_overrides = None
                                        })
                                    CancellationToken.None

                            for idle in [ None; Some true ] do
                                let! refused = direct idle
                                Expect.isError refused "interactive and print messages refused"

                            Expect.equal
                                (service.ObserveSession a.id).Value.snapshot.group_id
                                (Some gid)
                                "inspection shows membership"

                            let edit members =
                                ask service (GroupRequest.Edit(gid, { patch with members = members }))

                            let! _ = edit [ GroupMemberEdit.SetMuted(sid, true) ]

                            let coordinator () =
                                groupRequest
                                    service
                                    (requestId ())
                                    (GroupRequest.Post(gid, "default", Galatea.Protocol.GroupDispatch.Coordinator))

                            let! refused = coordinator ()
                            Expect.isError refused "muted coordinator cannot expand to all"
                            let! _ = edit [ GroupMemberEdit.Remove sid ]
                            let! resumed = direct (Some true)
                            Expect.isOk resumed "removal restores standalone print admission"
                            do! drain service
                            let other = BackendProjection.sessionText b.id
                            let! _ = edit [ GroupMemberEdit.SetCoordinator other ]
                            service.CloseSession b.id
                            let! refused = coordinator ()
                            Expect.isError refused "closed coordinator refuses the original dispatch"

                            Expect.isEmpty
                                (service.Host.GroupHistory(GroupId gid, 0L, 100))
                                "failed posts do not reach the timeline"
                        })
            })

let tests =
    testList
        "collaboration"
        [
            profileTests
            profileServiceTests
            wireTests
            creationTests
            routingTests
            testList "integration" [ admission; ordering ]
        ]
