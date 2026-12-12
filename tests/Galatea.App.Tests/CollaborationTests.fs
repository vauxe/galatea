module Galatea.App.CollaborationTests

open Galatea.Core
open System
open System.Collections.Concurrent
open System.IO
open System.Runtime.ExceptionServices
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
        workspace = Galatea.Agent.Workspace.Dir(root, WorkspaceAccess.ReadWrite)
        extraDirs = []
        profile = None
        rawPrompt = false
        tools = Set.empty
        mode = PermissionMode.Default
        escalation = EscalationPolicy.Ask
    }

let private profile name body : Profile =
    {
        name = name
        display_name = Some "编辑 🧭"
        provider = None
        model = Some name
        reasoning_effort = None
        permission_mode = Some PermissionMode.Default
        escalation = Some EscalationPolicy.Ask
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
                            permission_mode = Some PermissionMode.Plan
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

                    File.WriteAllText(
                        file,
                        "---\r\nname: editor\r\ntools: [read]\r\npermission_mode: plan\r\n---\r\nexternal\r\n"
                    )

                    let edited = Profiles.get root "editor" |> ok
                    Expect.equal edited.system_prompt "external\r\n" "do not normalize the prompt"
                    Expect.equal edited.tools (Some [ "read" ]) "hot-read tools"
                    Expect.equal edited.permission_mode (Some PermissionMode.Plan) "hot-read permission mode"
                    Expect.isNone edited.raw_prompt "omitting raw mode leaves the default"

                    Expect.equal
                        (Profiles.delete root (ProfileName.create "editor") |> ok)
                        "editor"
                        "deletes the template"

                    Expect.isError (Profiles.get root "editor") "template no longer exists")
            testCase "YAML refuses duplicate frontmatter keys with distinct values"
            <| fun () ->
                let raw =
                    "---\nname: editor\npermission_mode: default\npermission_mode: bypass\n---\nbody"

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

                        Expect.isError
                            (ProfileName.tryCreate name |> Result.bind (Profiles.delete root))
                            "unsafe delete"

                    for raw in
                        [
                            "no frontmatter"
                            "---\nname: other\n---\n"
                            "---\nname: editor\nname: editor\n---\n"
                            "---\nname: editor\ntools: read\n---\n"
                            "---\nname: editor\ntools: [read, read]\n---\n"
                            "---\nname: editor\nraw_prompt: yes\n---\n"
                            "---\nname: editor\nsystem_prompt: inline\n---\n"
                            "---\nname: editor\n---\n" + String('x', 65_537)
                        ] do
                        Expect.isError (Profiles.parse "editor" raw) "refuses malformed frontmatter"

                    Expect.equal
                        (Profiles.parse "editor" "---\nname: editor\npermission_mode: unknown\n---\n")
                        (Error "Profile permission_mode must be plan, default, or bypass.")
                        "lists the valid permission modes"

                    let folder = Directory.CreateDirectory(Path.Combine(root, "profiles")).FullName
                    let outside = Path.Combine(root, "elsewhere.md")
                    File.WriteAllText(outside, "---\nname: editor\n---\noutside")
                    let linked = Path.Combine(folder, "editor.md")
                    File.CreateSymbolicLink(linked, outside) |> ignore
                    Expect.isError (Profiles.get root "editor") "rejects symlink read"
                    Expect.isError (Profiles.save root (profile "editor" "replacement")) "rejects symlink write"
                    Expect.isError (Profiles.delete root (ProfileName.create "editor")) "rejects deleting a symlink"
                    Expect.equal (Profiles.list root |> ok) [] "excludes links"
                    File.Delete linked
                    Directory.Delete folder
                    Directory.CreateSymbolicLink(folder, root) |> ignore
                    Expect.isError (Profiles.list root) "rejects linked profile directory")
            testCase "composes only offered tool contracts and supports a byte-exact bare prompt"
            <| fun () ->
                withDirectorySync "role-instructions-" (fun root ->
                    let build directory settings tools =
                        AgentInstructions.buildKey directory (InstructionKey.create settings tools)

                    let work = Directory.CreateDirectory(Path.Combine(root, "work")).FullName
                    File.WriteAllText(Path.Combine(root, "AGENTS.md"), "global guidance")
                    File.WriteAllText(Path.Combine(work, "AGENTS.md"), "workspace guidance")
                    let memory = ProjectMemory.path root work
                    Directory.CreateDirectory(Path.GetDirectoryName memory |> nonNull) |> ignore
                    File.WriteAllText(memory, "project memory")

                    let text = "Speak candidly. \r\n"

                    let styled =
                        build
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
                        build
                            root
                            { settings work with
                                rawPrompt = true
                                instructions = Some text
                            }
                            (set [ "read"; "shell" ])

                    Expect.equal raw text "bare prompt skips all other text"

                    let ordinary =
                        build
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
                    tools = Fixtures.fixedToolCatalog { adapters = tools; shell = None }
                    stop = fun _ _ _ -> Task.FromResult(Ok())

                    close = fun () -> Task.CompletedTask
                }
        )

let private detail (service: AgentService) id =
    service.SubscribeSession (Request.SubscribeSession("probe", id)) (Some id)
    |> snd

let private withProfileServiceUsing configure body =
    withDirectorySync "profile-service-" (fun fixture ->
        let root = Directory.CreateDirectory(Path.Combine(fixture, "data")).FullName
        let config = Config.parse "{}" |> ok
        File.WriteAllText(Path.Combine(root, "config.json"), "{}")
        use store = Store.Open(Config.storeDirectory root)

        use transport =
            SocketInput.create root HostLimits.maxClients ignore CancellationToken.None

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
            AgentService
                .Open(root, configuration, store, transport, configure services, CancellationToken.None)
                .GetAwaiter()
                .GetResult()

        body service transport)

let private withProfileService body = withProfileServiceUsing id body

let private profileSettings (service: AgentService) =
    let fixture = Directory.GetParent service.Directory |> nonNull
    settings (fixture.CreateSubdirectory("work").FullName)

let private profileServiceTests =
    testList
        "profile service/unit"
        [
            testCase "fork holds exclusive Session access before creating its destination"
            <| fun () ->
                withProfileService (fun service _ ->
                    let settings =
                        { profileSettings service with
                            tools = set [ "mounted" ]
                        }

                    let source = service.Host.CreateSession(service.Store, settings) |> ok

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
                            service.ChangeSessions(
                                [ source.id ],
                                fun () ->
                                    entered.Set()
                                    release.Wait(TimeSpan.FromSeconds 5.) |> ignore
                                    Ok()
                            )
                            |> fun work -> work.GetAwaiter().GetResult() |> ok)

                    Expect.isTrue (entered.Wait(TimeSpan.FromSeconds 5.)) "a message admission holds shared access"

                    use cancellation = new CancellationTokenSource()

                    let cancelled: Task<Result<unit, string>> =
                        service.ChangeSessions(
                            [ source.id ],
                            (fun () -> failtest "cancelled waiter acquired the root"),
                            cancellation = cancellation.Token
                        )

                    cancellation.Cancel()

                    Expect.throwsT<TaskCanceledException>
                        (fun () -> cancelled.WaitAsync(TimeSpan.FromSeconds 2.).GetAwaiter().GetResult() |> ignore)
                        "only this waiter leaves"

                    Expect.isFalse reader.IsCompleted "the holder retains its lease"

                    let destination = SessionId(SessionTarget.ofSelector "exclusive-fork")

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

                        Expect.isNone (service.Store.Session destination) "no destination is exposed while fork waits"
                    finally
                        release.Set()
                        reader.GetAwaiter().GetResult()

                    Expect.isOk (pending.GetAwaiter().GetResult()) "fork completes after the admission releases"

                    Expect.equal
                        (service.Store.Session destination).Value.activatedTools
                        (Set.singleton "mounted")
                        "fork inherits selected activations"

                    Expect.equal
                        (service.Store.Path destination |> List.map _.body)
                        (service.Store.Path source.id |> List.map _.body)
                        "the completed destination has its entire history")

            testCase "forking a child preserves its own profile and raw prompt mode"
            <| fun () ->
                withProfileService (fun service _ ->
                    let settings =
                        { profileSettings service with
                            instructions = Some "literal prompt"
                        }

                    let root =
                        service.Host.CreateSession(
                            service.Store,
                            settings,
                            id = SessionId "profile-root",
                            selector = "profile-root"
                        )
                        |> ok

                    let child =
                        service.Store.CreateSession(
                            { settings with
                                profile = Some "reviewer"
                                rawPrompt = true
                            },
                            lineageFor service.Store (Some root.id) None,
                            None,
                            DateTimeOffset.UtcNow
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

                    let fork =
                        service.Store.Session(SessionId(SessionTarget.ofSelector "child-fork"))
                        |> Option.get

                    Expect.equal
                        (fork.settings.profile, fork.settings.rawPrompt)
                        (Some "reviewer", true)
                        "fork keeps the effective root profile and raw mode"

                    Expect.equal fork.settings.instructions settings.instructions "fork keeps the inherited prompt")

            testCase "backend error receipts have the same target over in-process and socket protocols"
            <| fun () ->
                withProfileService (fun service _ ->
                    let session =
                        service.Host.CreateSession(service.Store, profileSettings service) |> ok

                    let id = BackendProjection.sessionText session.id

                    let query =
                        { ConversationQuery.empty with
                            cursor = Some "invalid"
                        }

                    for request, code in
                        [
                            Request.ReadHistory(
                                "history",
                                {
                                    session = id
                                    view = HistoryReadView.Conversation query
                                }
                            ),
                            ProblemCode.InvalidRequest
                            Request.Settings(
                                "stale",
                                SettingsRequest.Update("stale", [ ConfigurationSection.Model None ])
                            ),
                            ProblemCode.Conflict
                            Request.DeleteSession("delete", id, false), ProblemCode.ActiveSubtree
                        ] do
                        let frame =
                            (AgentRequests.handle service request CancellationToken.None).GetAwaiter().GetResult()
                            |> ok

                        match frame with
                        | ServerFrame.Problem problem ->
                            Expect.equal
                                (problem.id, problem.code, problem.session)
                                (Some(Request.id request), code, None)
                                "producer owns only a request ID"
                        | other -> failtestf "Expected a refusal, got %O" other

                        Expect.equal
                            (Protocol.encode frame
                             |> ClientProtocol.readFrame ClientLimits.maxObjectUtf8Bytes)
                            (Ok frame)
                            "complete refusal survives the wire")

            testCase "host status splits a single Session by task ID and preserves its full waiting state"
            <| fun () ->
                withProfileService (fun service _ ->
                    let root = service.Host.CreateSession(service.Store, profileSettings service) |> ok

                    service.Store.Append(
                        root.id,
                        MessageBody.Input(Source.User, [ Part.Text "turn" ]),
                        DateTimeOffset.UtcNow
                    )
                    |> ignore

                    let database = Path.Combine(service.Store.Directory, "galatea.sqlite")
                    use db = new SqliteConnection($"Data Source={database};Pooling=False")
                    db.Open()
                    use insert = db.CreateCommand()

                    insert.CommandText <-
                        """WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<2050)
                        INSERT INTO tasks(id,session_id,turn_id,call_id,name,arguments,state,output)
                        SELECT printf('task-%04d',i),session_id,id,printf('call-%d',i),@name,'{}',
                               CASE WHEN i=2050 THEN '"WaitingForAnswer"' ELSE '"Running"' END,'output'
                        FROM messages,n WHERE session_id=@session"""

                    insert.Parameters.AddWithValue("@name", String('<', 512)) |> ignore

                    insert.Parameters.AddWithValue("@session", BackendProjection.sessionText root.id)
                    |> ignore

                    insert.ExecuteNonQuery() |> ignore
                    let pages = ResizeArray<HostStatusSnapshot>()

                    let rec read cursor =
                        let page = service.HostStatus(cursor, None, CancellationToken.None) |> ok
                        pages.Add page
                        let row = List.exactlyOne page.sessions
                        Expect.equal row.state SessionRunState.Waiting "waiting task may be on another page"
                        Expect.isNonEmpty row.tasks "every continuation advances"
                        let frame = Protocol.encode (ServerFrame.Reply("q", HostReply.HostStatus(page)))
                        Expect.isLessThanOrEqual (Utf8.byteCount frame) ClientLimits.maxObjectUtf8Bytes "wire envelope"

                        Expect.isLessThanOrEqual
                            (Utf8.byteCount (Protocol.encodeStatus page))
                            ClientLimits.maxReplyUtf8Bytes
                            "payload"

                        page.cursor |> Option.iter (Some >> read)

                    read None
                    Expect.isGreaterThan pages.Count 2 "multiple task continuations"
                    let ids = [ for i in 1..2050 -> sprintf "task-%04d" i ]

                    let tasks =
                        pages
                        |> Seq.collect _.sessions
                        |> Seq.collect _.tasks
                        |> Seq.map _.task_id
                        |> Seq.toList

                    Expect.equal tasks ids "wire chunks neither skip nor repeat IDs"
                    let merged = HostStatusSnapshot.merge (pages[0], Seq.skip 1 pages)

                    Expect.equal
                        ((List.exactlyOne merged.sessions).tasks |> List.map _.task_id)
                        ids
                        "one complete Session")

            testCase "settling a lookahead task does not skip its open Session"
            <| fun () ->
                withProfileService (fun service _ ->
                    let settings = profileSettings service

                    service.Host.CreateSession(service.Store, settings, id = SessionId "aaa")
                    |> ok
                    |> ignore

                    let golden =
                        service.Host.CreateSession(service.Store, settings, id = SessionId "golden")
                        |> ok

                    let now = DateTimeOffset.UtcNow
                    let turn = service.Store.Append(golden.id, MessageBody.Notice "turn", now)

                    let call =
                        {
                            id = "call"
                            name = "tool"
                            arguments = "{}"
                        }

                    let pending =
                        service.Store.CreateTask(
                            golden.id,
                            call,
                            (TaskState.Active ActiveTaskState.Pending),
                            turn.message.id
                        )

                    let page cursor =
                        service.HostStatus(cursor, Some 1, CancellationToken.None) |> ok

                    let first = page None
                    Expect.equal (List.exactlyOne first.sessions).session "aaa" "first page"
                    Expect.isSome first.cursor "lookahead sees golden"

                    service.Store.SetTaskState(pending.id, TaskState.Done Outcome.Cancelled, now)
                    |> ignore

                    let second = page first.cursor
                    let row = List.exactlyOne second.sessions
                    Expect.equal row.session "golden" "unseen Session survives task settlement"
                    Expect.isEmpty row.tasks "settled task disappears"
                    Expect.isNone second.cursor "last Session")

            testCase "a one-row status cursor keeps children with their parent across pages"
            <| fun () ->
                withProfileService (fun service _ ->
                    let settings = profileSettings service

                    let root =
                        service.Host.CreateSession(service.Store, settings, id = SessionId "middle")
                        |> ok

                    let child =
                        service.Store.CreateSession(
                            settings,
                            lineageFor service.Store (Some root.id) None,
                            None,
                            DateTimeOffset.UtcNow,
                            id = SessionId "aaa"
                        )
                        |> ok

                    let other =
                        service.Host.CreateSession(service.Store, settings, id = SessionId "other")
                        |> ok

                    let next cursor =
                        service.HostStatus(cursor, Some 1, CancellationToken.None) |> ok

                    let first = next None
                    let second = next first.cursor
                    let last = next second.cursor
                    Expect.isSome first.cursor "child continuation"
                    Expect.isSome second.cursor "next root continuation"
                    Expect.isNone last.cursor "last root ends the page stream"

                    Expect.equal
                        ([ first; second; last ]
                         |> List.map (fun page -> SessionId (List.exactlyOne page.sessions).session))
                        [ root.id; child.id; other.id ]
                        "tree order survives page boundaries")

            testCase "host status bounds escaped titles before encoding the frame"
            <| fun () ->
                withProfileService (fun service _ ->
                    let settings = profileSettings service

                    let statusSession =
                        service.Host.CreateSession(service.Store, settings, title = String('<', 180000))
                        |> ok

                    let status = service.HostStatus(None, None, CancellationToken.None) |> ok

                    let row =
                        status.sessions
                        |> List.find (fun row -> row.session = BackendProjection.sessionText statusSession.id)

                    Expect.equal
                        row.title
                        (Some(String('<', SessionSummary.maxDisplayBytes)))
                        "status limits titles before escaping"

                    let wire =
                        Protocol.encode (ServerFrame.Reply("status", HostReply.HostStatus(status)))

                    Expect.isLessThan
                        (System.Text.Encoding.UTF8.GetByteCount wire)
                        ClientLimits.maxObjectUtf8Bytes
                        "full status frame fits")

            testCase "deleting a missing canonical ID preserves the root named after it"
            <| fun () ->
                withProfileService (fun service _ ->
                    let create selector =
                        service.Host.CreateSession(
                            service.Store,
                            profileSettings service,
                            id = SessionId(SessionTarget.ofSelector selector),
                            selector = selector
                        )
                        |> ok

                    let a = create "first"
                    let id = BackendProjection.sessionText a.id
                    let b = create id

                    let send request =
                        AgentRequests.handle service request CancellationToken.None
                        |> fun work -> work.GetAwaiter().GetResult() |> ok

                    let delete = Request.DeleteSession("del", id, true)
                    Expect.isTrue (Response.matches delete (send delete)) "first deletion succeeds"

                    match send delete with
                    | ServerFrame.Problem error ->
                        Expect.equal error.code ProblemCode.NotFound "second deletion misses"
                    | frame -> failtestf "unexpected deletion %O" frame

                    Expect.isFalse
                        (Response.matches
                            delete
                            (ServerFrame.Reply("del", HostReply.Deleted(BackendProjection.sessionText b.id, 1))))
                        "selector collision cannot acknowledge deletion"

                    Expect.equal (service.Store.Session b.id) (Some b) "other root preserved"

                    match send (Request.GetSession("read", id)) with
                    | ServerFrame.Problem error -> Expect.equal error.code ProblemCode.NotFound "bound read misses"
                    | frame -> failtestf "unexpected detail %O" frame

                    Expect.equal
                        (send (Request.SubscribeSession("sub", id)))
                        (ServerFrame.Reply("sub", HostReply.Subscribed(Some id)))
                        "bound subscription cannot move to B")

            testCase "deletion waits for an ordinary mutation and observes cancellation while waiting"
            <| fun () ->
                withProfileService (fun service _ ->
                    let root = service.Host.CreateSession(service.Store, profileSettings service) |> ok

                    let target = BackendProjection.sessionText root.id

                    let release =
                        TaskCompletionSource<Result<unit, string>>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let editing = service.ChangeSessionsAsync([ root.id ], fun () -> release.Task)
                    use caller = new CancellationTokenSource()
                    let cancelled = service.DeleteSession(target, true, caller.Token)

                    try
                        Expect.isFalse cancelled.IsCompleted "ordinary root contention waits"
                        caller.Cancel()

                        Expect.throwsT<TaskCanceledException>
                            (fun () -> cancelled.GetAwaiter().GetResult() |> ignore)
                            "waiting deletion honors cancellation"

                        Expect.isFalse
                            (service.Store.Session root.id).Value.closed
                            "cancelled admission leaves root open"

                        let deleting = service.DeleteSession(target, true)
                        Expect.isFalse deleting.IsCompleted "deletion waits for the edit to finish"
                        release.SetResult(Ok())
                        editing.GetAwaiter().GetResult() |> ok
                        Expect.equal (deleting.GetAwaiter().GetResult()) (Ok(root.id, 1)) "delete runs after the edit"
                    finally
                        release.TrySetResult(Ok()) |> ignore)

            testCase "caller cancellation during subtree closure still deletes the Session rows"
            <| fun () ->
                withProfileService (fun service _ ->
                    use caller = new CancellationTokenSource()

                    let root = service.Host.CreateSession(service.Store, profileSettings service) |> ok

                    let writer = service.Store.ConnectionHandles[0]
                    // closeSession has updated the Session row when it begins sealing owned worktrees.
                    let trace =
                        SQLitePCL.strdelegate_trace (fun _ sql ->
                            if sql.StartsWith("UPDATE worktrees SET state='sealed'", StringComparison.Ordinal) then
                                caller.Cancel())

                    SQLitePCL.raw.sqlite3_trace (writer, trace, (null: objnull))

                    try
                        let result =
                            service
                                .DeleteSession(BackendProjection.sessionText root.id, true, caller.Token)
                                .GetAwaiter()
                                .GetResult()

                        Expect.isTrue caller.IsCancellationRequested "cancellation reached destructive work"
                        Expect.equal result (Ok(root.id, 1)) "deletion finished"
                        Expect.isNone (service.Store.Session root.id) "closed row removed"
                    finally
                        SQLitePCL.raw.sqlite3_trace (
                            writer,
                            Unchecked.defaultof<SQLitePCL.strdelegate_trace>,
                            (null: objnull)
                        ))

            testCase "uncommitted first input leaves no receipt, root, occupied selector or publication"
            <| fun () ->
                withProfileService (fun service _ ->
                    let id = SessionId(SessionTarget.ofSelector "pending")
                    let key = BackendProjection.sessionText id
                    let path = service.Store.SessionDirectory id
                    Directory.CreateDirectory path |> ignore
                    let foreign = Path.Combine(path, "existing")
                    File.WriteAllText(foreign, "owned elsewhere")

                    let send () =
                        use stage = service.Store.StageSession()

                        service.Host.CreateRootInput(
                            profileSettings service,
                            id,
                            "pending",
                            None,
                            None,
                            stage,
                            Source.System "user-shell",
                            [ Part.Text "first" ],
                            {
                                id = "request"
                                nonInteractive = false
                                digest = "digest"
                            },
                            false,
                            0
                        )

                    Expect.throwsT<IOException> (fun () -> send () |> ignore) "target cannot be overwritten"
                    Expect.isTrue (File.Exists foreign) "foreign file survives"
                    Expect.isNone (service.Store.Session id) "rolled back root"
                    Expect.isNone (service.Store.Received(id, "request")) "rolled back receipt"
                    Expect.isNone (detail service key) "no subscription baseline"
                    Expect.isEmpty (service.SessionPage SessionsQuery.empty |> ok).entries "listing"
                    Expect.isEmpty (service.HostStatus(None, None, CancellationToken.None) |> ok).sessions "status"
                    Directory.Delete(path, true)
                    let stored = send () |> ok
                    service.PublishSession id

                    Expect.equal
                        (service.Store.Received(id, "request"))
                        (Some(
                            { stored with
                                message =
                                    { stored.message with
                                        at =
                                            DateTimeOffset.FromUnixTimeMilliseconds(
                                                stored.message.at.ToUnixTimeMilliseconds()
                                            )
                                    }
                            },
                            Some "digest"
                        ))
                        "retried first message"

                    Expect.isSome (detail service key) "committed root is subscribable")

            testCase "fork failures roll back copied files and history before publishing"
            <| fun () ->
                for fault in [ "copy"; "append" ] do
                    withProfileService (fun service _ ->
                        let settings = profileSettings service
                        let source = service.Host.CreateSession(service.Store, settings) |> ok

                        service.Store.Append(
                            source.id,
                            MessageBody.Input(
                                Source.User,
                                [ Part.Text "kept"; Part.Saved(FileRef "files/kept", "preview") ]
                            ),
                            DateTimeOffset.UtcNow
                        )
                        |> ignore

                        service.PublishSession source.id
                        let target = SessionId(SessionTarget.ofSelector "forked")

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
                            File.Delete(Path.Combine(files, "kept"))

                            File.CreateSymbolicLink(
                                Path.Combine(files, "kept"),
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
                            Expect.isError (fork ()) "a referenced symlink is refused"
                        else
                            use inserting = new ManualResetEventSlim(false)
                            use resume = new ManualResetEventSlim(false)
                            let writer = service.Store.ConnectionHandles[0]

                            let trace =
                                SQLitePCL.strdelegate_trace (fun _ sql ->
                                    if
                                        sql
                                            .TrimStart()
                                            .StartsWith("INSERT INTO messages(", StringComparison.OrdinalIgnoreCase)
                                    then
                                        inserting.Set()
                                        resume.Wait(TimeSpan.FromSeconds 10.) |> ignore)

                            SQLitePCL.raw.sqlite3_trace (writer, trace, (null: objnull))
                            let running = Task.Run(fun () -> fork ())

                            try
                                try
                                    Expect.isTrue
                                        (inserting.Wait(TimeSpan.FromSeconds 10.))
                                        "fork reached the injected write failure"

                                    let id = BackendProjection.sessionText target

                                    let reply =
                                        (AgentRequests.handle
                                            service
                                            (Request.Subscribe("fork-probe", Some id))
                                            CancellationToken.None)
                                            .WaitAsync(TimeSpan.FromSeconds 5.)
                                            .GetAwaiter()
                                            .GetResult()
                                        |> ok

                                    Expect.equal
                                        reply
                                        (ServerFrame.Reply("fork-probe", HostReply.Subscribed(Some id)))
                                        "subscription resolved the actual fork destination"

                                    let listed = service.SessionPage SessionsQuery.empty |> ok

                                    Expect.isFalse
                                        (listed.entries |> List.exists (fun row -> row.snapshot.session = id))
                                        "fork hidden during history copy"

                                    let status = service.HostStatus(None, None, CancellationToken.None) |> ok

                                    Expect.isFalse
                                        (status.sessions |> List.exists (fun row -> row.session = id))
                                        "status hides the pending fork"

                                    Expect.isNone (detail service id) "fork row cannot supply a baseline before commit"
                                finally
                                    resume.Set()
                            finally
                                try
                                    Expect.throwsT<SqliteException>
                                        (fun () -> running.GetAwaiter().GetResult() |> ignore)
                                        "history commit fails"
                                finally
                                    SQLitePCL.raw.sqlite3_trace (
                                        writer,
                                        Unchecked.defaultof<SQLitePCL.strdelegate_trace>,
                                        (null: objnull)
                                    )

                        Expect.isNone (service.Store.Session target) "no orphan Session"
                        Expect.isFalse (Directory.Exists(service.Store.SessionDirectory target)) "no orphan files"

                        Expect.isNone
                            (detail service (BackendProjection.sessionText target))
                            "no orphan subscription baseline"

                        if fault = "copy" then
                            File.Delete(Path.Combine(files, "kept"))
                            File.WriteAllText(Path.Combine(files, "kept"), "copied")
                        else
                            command.CommandText <- "DROP TRIGGER refuse_fork;"
                            command.ExecuteNonQuery() |> ignore

                        File.WriteAllText(Path.Combine(files, "unreferenced"), "unrelated")
                        Expect.isOk (fork ()) "retry reuses the selector"

                        Expect.isFalse
                            (File.Exists(Path.Combine(service.Store.SessionDirectory target, "files", "unreferenced")))
                            "fork copies only referenced files"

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
                withDirectory "service-drain-" (fun fixture ->
                    task {
                        let root = Directory.CreateDirectory(Path.Combine(fixture, "data")).FullName
                        let work = Directory.CreateDirectory(Path.Combine(fixture, "work")).FullName
                        let config = Config.parse "{}" |> ok
                        File.WriteAllText(Path.Combine(root, "config.json"), "{}")
                        use store = Store.Open(Config.storeDirectory root)

                        use transport =
                            SocketInput.create root HostLimits.maxClients ignore CancellationToken.None

                        let configuration = ClientSettings.State(root, config)
                        use shutdown = new CancellationTokenSource()

                        let entered =
                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        let canceled =
                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        let release =
                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        let mutable owner: AgentService option = None
                        let mutable serviceClosing: Task option = None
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
                                effect = ToolEffect.ReadOnly
                                requiresWorkspace = true
                                inlineWait = fun _ -> ToolInlineWait.Background
                                target = fun _ _ -> Ok(Target.Path work)
                                run =
                                    fun context _ token ->
                                        task {
                                            use _registration =
                                                token.Register(fun () -> canceled.TrySetResult() |> ignore)

                                            entered.SetResult()
                                            do! release.Task

                                            Expect.isFalse
                                                serviceClosing.Value.IsCompleted
                                                "the worker is still part of service shutdown"

                                            let service = owner.Value
                                            service.Store.Session context.session |> ignore
                                            use cleanup = new CancellationTokenSource(TimeSpan.FromSeconds 2.)

                                            let! changed =
                                                service.ChangeSessions(
                                                    [ context.session ],
                                                    (fun () -> Ok()),
                                                    cancellation = cleanup.Token
                                                )

                                            changed |> ok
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

                        let! service =
                            AgentService.Open(root, configuration, store, transport, services |> ok, shutdown.Token)

                        use _service = service :> IAsyncDisposable
                        owner <- Some service

                        let settings =
                            { settings work with
                                tools = Set.singleton "slow"
                            }

                        let session = service.Host.CreateSession(service.Store, settings) |> ok
                        service.Host.Send(session.id, [ Part.Text "start" ]) |> ok |> ignore

                        try
                            do! entered.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                            do! shutdown.CancelAsync()
                            do! canceled.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                            let closing = (service :> IAsyncDisposable).DisposeAsync().AsTask()
                            serviceClosing <- Some closing
                            Expect.isFalse closing.IsCompleted "shutdown still owns the slow worker"
                        finally
                            release.TrySetResult() |> ignore

                        do! serviceClosing.Value.WaitAsync(TimeSpan.FromSeconds 5.)
                        Expect.isTrue checkedResources "the late worker used live Group storage and session locks"
                    })

            testCase "side questions refuse a reserved fork target before it receives its history"
            <| fun () ->
                withProfileService (fun service _ ->
                    let source =
                        service.Host.CreateSession(service.Store, profileSettings service) |> ok

                    let target = SessionId(SessionTarget.ofSelector "copying")

                    service.ChangeSessions(
                        [ source.id; target ],
                        fun () ->
                            service.Host.CreateSession(service.Store, source.settings, id = target)
                            |> ok
                            |> ignore

                            let answer =
                                AgentRequests.handle
                                    service
                                    (Request.Btw("btw", BackendProjection.sessionText target, "history?"))
                                    CancellationToken.None

                            Expect.equal
                                (answer.GetAwaiter().GetResult())
                                (Error "A conflicting Session or Group edit is in progress.")
                                "fork lease fences its empty target"

                            Ok()
                    )
                    |> fun work -> work.GetAwaiter().GetResult() |> ok)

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
                        (Error(SettingsWriteError.Refused "The host is stopping."))
                        "update refusal")

            testCase "cancelled MCP reload preserves the committed permission setting"
            <| fun () ->
                use caller = new CancellationTokenSource()

                let configure (services: Services) =
                    { services with
                        tools =
                            { services.tools with
                                reload =
                                    fun _ _ token ->
                                        caller.Cancel()
                                        Task.FromCanceled<Result<string list * SessionId list, string>>(token)
                            }
                    }

                withProfileServiceUsing configure (fun service _ ->
                    let current = service.GetSettings None |> ok

                    let running =
                        service.UpdateSettings(
                            current.version,
                            [
                                ConfigurationSection.Mcp(Some [])
                                ConfigurationSection.Permissions(
                                    Some
                                        { PermissionsDto.empty with
                                            allow_unsandboxed = Some false
                                        }
                                )
                            ],
                            caller.Token
                        )

                    try
                        running.GetAwaiter().GetResult() |> ignore
                        failtest "caller cancellation is preserved"
                    with :? OperationCanceledException ->
                        ()

                    Expect.isFalse (service.Configuration.AllowUnsandboxed()) "permissions remain committed")

            testCase "profile CRUD progresses while another thread owns the publication gate"
            <| fun () ->
                withProfileService (fun service transport ->
                    let role = profile "editor" "Review changes."

                    transport.Order(fun () ->
                        let request =
                            Task.Run(fun () ->
                                [
                                    ProfileRequest.Save role
                                    ProfileRequest.List
                                    ProfileRequest.Get(ProfileName.create role.name)
                                    ProfileRequest.Delete(ProfileName.create role.name)
                                    ProfileRequest.List
                                ]
                                |> List.map (service.ProfileRequest >> ok))

                        Expect.isTrue
                            (request.Wait(TimeSpan.FromSeconds 3.))
                            "profile requests do not wait for publication"

                        Expect.equal
                            request.Result
                            [
                                ProfileReply.Saved role
                                ProfileReply.Listed [ role.name ]
                                ProfileReply.Found role
                                ProfileReply.Deleted role.name
                                ProfileReply.Listed []
                            ]
                            "profile CRUD preserves the existing replies"))
        ]

let private inlineSpec handle : InlineAgentSpec =
    {
        handle = handle
        role_prompt = Some("Play " + handle + ".")
        profile = None
        workspace = InlineWorkspace.None
        is_coordinator = false
        provider = None
        model = None
        reasoning_effort = Galatea.Protocol.Change.Keep
    }

let private requestId () = Guid.NewGuid().ToString("N")

let private groupRequest (service: AgentService) id operation =
    task {
        match! AgentRequests.handle service (Request.Group(id, operation)) CancellationToken.None with
        | Ok(ServerFrame.Reply(_, HostReply.Group(reply))) -> return Ok reply
        | Ok(ServerFrame.Problem problem) -> return Error problem.text
        | Ok other -> return failtestf "Unexpected notification %O" other
        | Error problem -> return Error problem
    }

let private ask service operation =
    task {
        let! reply = groupRequest service (requestId ()) operation
        return ok reply
    }

let private savedId =
    function
    | GroupReply.Saved id -> id
    | other -> failtestf "Expected Saved, got %O" other

let private found =
    function
    | GroupReply.Subscribed(Some snapshot) -> snapshot
    | other -> failtestf "Expected Subscribed, got %O" other

let private readSaved service reply =
    task {
        let! detail = ask service (GroupRequest.Subscribe(Some(savedId reply)))
        return found detail
    }

let private posted =
    function
    | GroupReply.Posted post -> post
    | other -> failtestf "Expected Posted, got %O" other

let private history =
    function
    | GroupReply.History page -> page.messages
    | other -> failtestf "Expected History, got %O" other

let private sessionSpec (session: Session) handle =
    GroupMemberSpec.ExistingSession(BackendProjection.sessionText session.id, Some handle, false)

let private input (request: ModelRequest) =
    request.messages
    |> List.rev
    |> List.tryPick (fun message ->
        match message.body with
        | MessageBody.Input(_, parts) -> Some(Part.displayText parts)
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

let private withConfiguredService configure configText (store: Store) root responder body =
    task {
        let config = Config.parse configText |> ok
        File.WriteAllText(Path.Combine(root, "config.json"), configText)
        let configuration = ClientSettings.State(root, config)

        use transport =
            SocketInput.create root HostLimits.maxClients ignore CancellationToken.None

        let! services = factory [] responder root configuration CancellationToken.None

        use! service =
            AgentService.Open(root, configuration, store, transport, configure (ok services), CancellationToken.None)

        return! body service
    }

let private withServiceUsing configText store root responder body =
    withConfiguredService id configText store root responder body

let private withService store root responder body =
    withServiceUsing "{}" store root responder body

let private drain (service: AgentService) =
    eventually 5. "Host and routing both drain" (fun () -> service.TrySealIfDrained(fun () -> true))

let private expectWirePage reply =
    let notification = ServerFrame.Reply("page", HostReply.Group(reply))
    let line = (NotificationLine.encode notification).bytes

    Expect.isLessThanOrEqual (line.Length - 1) ClientLimits.maxReplyUtf8Bytes "the entire reply fits the byte budget"

    Expect.isTrue
        (ClientProtocol.readFrame ClientLimits.maxObjectUtf8Bytes (Encoding.UTF8.GetString(line.Span)) = Ok notification)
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
                        GroupRequest.List(None, None)
                        GroupRequest.List(None, Some "0:next")
                        GroupRequest.Create(
                            "Round table",

                            [ member_; GroupMemberSpec.ExistingSession("root", None, false) ]
                        )
                        GroupRequest.Edit(
                            "group",
                            {
                                title = Some "Draft"
                                coordinator = Change.Keep
                                archived = None
                                additions = []
                                members = []
                            }
                        )
                        GroupRequest.Delete "group"
                        GroupRequest.Post("group", "@writer", Galatea.Protocol.GroupDispatch.NoteOnly)
                        GroupRequest.Post("group", "hello", Galatea.Protocol.GroupDispatch.All)
                        GroupRequest.Continue "group"
                        GroupRequest.History("group", Some 42L)
                        GroupRequest.Subscribe None
                    ]

                for operation in operations do
                    let request = Request.Group("req", operation)
                    let encoded = ClientProtocol.encode request
                    Expect.equal (Protocol.decode ClientLimits.maxObjectUtf8Bytes encoded) (Ok request) "group request"

                for notification in [ ServerFrame.Event(HostEvent.GroupDeleted "group") ] do
                    Expect.equal
                        (Protocol.encode notification
                         |> ClientProtocol.readFrame ClientLimits.maxObjectUtf8Bytes)
                        (Ok notification)
                        "group notification"

            testCase "group member wire snapshots omit storage and inactive turn fields"
            <| fun () ->
                use document =
                    System.Text.Json.JsonDocument.Parse(
                        """{"session_id":"root","handle":"reviewer","is_coordinator":false,"workspace":"dir_rw","muted":false,"pending_wakes":0}"""
                    )

                let member_ =
                    (TestJson.decode ProtocolCodecs.groupMember) document.RootElement |> ok

                Expect.isNone member_.turn_active "stored members never imply group turn ownership"
                Expect.isNone member_.question "stored members never imply a pending question"

                use encoded = System.Text.Json.JsonDocument.Parse(TestJson.text member_)
                let fields = encoded.RootElement.EnumerateObject() |> Seq.map _.Name |> Set.ofSeq
                Expect.isFalse (fields.Contains "last_seen_seq") "delivery watermark stays internal"
                Expect.isFalse (fields.Contains "joined_at") "join timestamp stays internal"

            testCase "a nested contract error identifies the field on the second group member"
            <| fun () ->
                let raw =
                    (TestJson.currentFrame
                        """{"type":"request","id":"x","op":"group","args":{"kind":"create","title":"A","members":[
                      {"kind":"existing_session","session_id":"first","is_coordinator":false},
                      {"kind":"inline_agent","spec":{"handle":"second","is_coordinator":false,"workspace":"none","model":null}}]}}""")

                Expect.equal
                    (Protocol.decode ClientLimits.maxObjectUtf8Bytes raw |> Result.mapError _.text)
                    (Error "$.args.members[1].spec.model has the wrong value type")
                    "the protocol preserves the index and union field"

            testCase "strict decoding rejects obsolete operations, fields and invalid inline specs"
            <| fun () ->
                let decode = Protocol.decode ClientLimits.maxObjectUtf8Bytes

                for raw in
                    [
                        """{"kind":"channel","id":"x","operation":"list"}"""
                        (TestJson.currentFrame
                            """{"type":"request","id":"x","op":"group","args":{"title":"A","mode":"dm","members":[],"kind":"create"}}""")
                        (TestJson.currentFrame
                            """{"type":"request","id":"x","op":"group","args":{"title":"A","mode":"mention","members":[],"ttl_budget":6,"kind":"create"}}""")
                        (TestJson.currentFrame
                            """{"type":"request","id":"x","op":"group","args":{"title":"A","mode":"mention","members":[{"kind":"human","handle":"user"}],"kind":"create"}}""")
                        (TestJson.currentFrame
                            """{"type":"request","id":"x","op":"group","args":{"group_id":"r","handle":"user","content":"hi","delivery":{"kind":"note_only"},"kind":"post"}}""")
                        (TestJson.currentFrame
                            """{"type":"request","id":"x","op":"group","args":{"group_id":"r","content":"hi","mentions":[],"delivery":{"kind":"note_only"},"kind":"post"}}""")
                        (TestJson.currentFrame
                            """{"type":"request","id":"x","op":"group","args":{"group_id":"r","content":"hi","delivery":{"kind":"wake","member_ids":["same","same"]},"kind":"post"}}""")
                        (TestJson.currentFrame
                            """{"type":"request","id":"x","op":"group","args":{"group_id":"r","content":"hi","delivery":{"kind":"wake","member_ids":[]},"kind":"post"}}""")
                        (TestJson.currentFrame
                            """{"type":"request","id":"x","op":"group","args":{"group_id":"r","handle":"writer","kind":"trigger"}}""")
                        (TestJson.currentFrame
                            """{"type":"request","id":"x","op":"group","args":{"group_id":"r","expected_revision":0,"kind":"update"}}""")
                        (TestJson.currentFrame
                            """{"type":"request","id":"x","op":"group","args":{"group_id":"r","expected_revision":0,"title":null,"mode":null,"archived":null,"kind":"update"}}""")
                        (TestJson.currentFrame
                            """{"type":"request","id":"x","op":"group","args":{"group_id":"r","expected_revision":-1,"kind":"delete"}}""")
                        (TestJson.currentFrame
                            """{"type":"request","id":"x","op":"group","args":{"group_id":"r","expected_revision":9223372036854775808,"kind":"delete"}}""")
                        (TestJson.currentFrame
                            """{"type":"request","id":"x","op":"group","args":{"page_size":16,"kind":"list"}}""")
                        (TestJson.currentFrame
                            """{"type":"request","id":"x","op":"group","args":{"group_id":"r","content":"post","delivery":"wake","kind":"post"}}""")
                        (TestJson.currentFrame
                            """{"type":"request","id":"x","op":"group","args":{"group_id":"r","after":-1,"kind":"history"}}""")
                        (TestJson.currentFrame
                            """{"type":"request","id":"x","op":"group","args":{"group_id":"r","after":9223372036854775808,"kind":"history"}}""")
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
                                        workspace =
                                            InlineWorkspace.DirRw(
                                                AbsolutePath.create (Path.Combine(Path.GetTempPath(), requestId ()))
                                            )
                                        role_prompt = None
                                        reasoning_effort = Galatea.Protocol.Change.Clear
                                        is_coordinator = false
                                    }
                            ]
                        )
                    )

                Expect.equal (decode (ClientProtocol.encode create)) (Ok create) "existence is checked by the backend"

                let invalidNotice =
                    (TestJson.currentFrame
                        """{"type":"event","event":"group.message","data":{"group_id":"r","seq":1,"id":"m","sender_kind":"human","handle":"x","content":"hi"}}""")

                Expect.isError (ClientProtocol.readFrame ClientLimits.maxObjectUtf8Bytes invalidNotice) "old actor"
        ]

let private patch =
    {
        title = None
        coordinator = Change.Keep
        archived = None
        additions = []
        members = []
    }

let private creationTests =
    testList
        "group creation/unit"
        [
            testCaseTask "group directory advances empty search pages and counts members without sending rosters"
            <| fun () ->
                withDirectory "group-directory-" (fun work ->
                    task {
                        let root = Directory.CreateDirectory(Path.Combine(work, "data")).FullName
                        use store = Store.Open(Config.storeDirectory root)

                        do!
                            withService
                                store
                                root
                                (fun _ _ _ -> failtest "listing does not wake a Session")
                                (fun service ->
                                    task {
                                        for i in 1..128 do
                                            store.CreateGroup(
                                                GroupId $"!{i:D3}",
                                                "Other",
                                                [],
                                                DateTimeOffset.UnixEpoch
                                            )
                                            |> ok
                                            |> ignore

                                        let a = service.Host.CreateSession(service.Store, settings work) |> ok

                                        let! saved =
                                            ask service (GroupRequest.Create("Équipe", [ sessionSpec a "Reviewer" ]))

                                        let id = savedId saved

                                        let read query cursor =
                                            task {
                                                let! result = ask service (GroupRequest.List(Some query, cursor))

                                                match result with
                                                | GroupReply.Listed(rows, next) -> return rows, next
                                                | other ->
                                                    return failtestf "Expected a Group directory page, got %O" other
                                            }

                                        for query in [ "review"; "éQUIPE" ] do
                                            let! first, next = read query None
                                            Expect.isEmpty first "scanning a bounded page can return no matches"
                                            Expect.isSome next "a cursor advances past the scanned groups"
                                            let! rows, last = read query next
                                            Expect.isNone last "no more groups"

                                            Expect.sequenceEqual
                                                (rows |> List.map (fun row -> row.group_id, row.member_count))
                                                [ id, 1L ]
                                                "whole matching summary"
                                    })
                    })

            testCaseTask "group edits merge disjoint patches and validate removed members"
            <| fun () ->
                withDirectory "group-atomic-edit-" (fun work ->
                    task {
                        let root = Directory.CreateDirectory(Path.Combine(work, "data")).FullName
                        use store = Store.Open(Config.storeDirectory root)

                        do!
                            withService store root (fun _ _ _ -> failtest "editing does not wake work") (fun service ->
                                task {
                                    let a = service.Host.CreateSession(service.Store, settings work) |> ok
                                    let b = service.Host.CreateSession(service.Store, settings work) |> ok

                                    let! opened =
                                        ask service (GroupRequest.Create("Before", [ sessionSpec a "alpha" ]))

                                    let! group = readSaved service opened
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
                                                        coordinator = Change.Clear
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

                                    let! latestGroup = readSaved service latest
                                    Expect.equal latestGroup.title "Latest" "last shared-field write wins"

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

                                    let! group = readSaved service opened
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
            testCaseTask "socket publication progresses while an evicted writer blocks in cancellation"
            <| fun () ->
                withDirectory "socket-eviction" (fun root ->
                    task {
                        use transport = SocketInput.create root 2 ignore CancellationToken.None

                        let entered =
                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        use release = new ManualResetEventSlim()
                        use output = new MemoryStream()

                        use writer = new ClientOutput(output, 1L, ignore)

                        use _registration =
                            writer.Cancellation.Register(fun () ->
                                entered.TrySetResult() |> ignore
                                release.Wait(TimeSpan.FromSeconds 5.) |> ignore)

                        let full = NotificationLine.encode (ServerFrame.Event HostEvent.ToolCatalogChanged)

                        let eviction = Task.Run(fun () -> transport.Order(fun () -> writer.Post full))

                        try
                            do! entered.Task.WaitAsync(TimeSpan.FromSeconds 3.)

                            let independent =
                                Task.Run(fun () -> transport.Publish(ServerFrame.Event HostEvent.ToolCatalogChanged))

                            do! independent.WaitAsync(TimeSpan.FromSeconds 2.)
                            do! eviction.WaitAsync(TimeSpan.FromSeconds 2.)
                        finally
                            release.Set()
                    })

            testCaseTask "Group rollback continues past a throwing discard and reports the failed tree"
            <| fun () ->
                withDirectory "group-rollback" (fun root ->
                    task {
                        use store = Store.Open(Config.storeDirectory root)

                        do!
                            withService store root (fun _ _ _ -> failtest "no model") (fun service ->
                                task {
                                    let prepare =
                                        function
                                        | GroupMemberSpec.InlineAgent spec ->
                                            Ok
                                                {
                                                    sessionId = SessionId spec.handle
                                                    handle = spec.handle
                                                    isCoordinator = false
                                                    workspace = MemberWorkspace.Checkout(settings root, root)
                                                    defaultTools = None
                                                }
                                        | _ -> failtest "inline member required"

                                    let acquire (SessionId id) _ _ =
                                        if id = "third" then
                                            Task.FromResult(Error "checkout failed")
                                        else
                                            let wt =
                                                {
                                                    id = id
                                                    repoRoot = root
                                                    path = Path.Combine(root, id)
                                                    baseCommit = "base"
                                                }

                                            store.ReserveWorktree(wt, DateTimeOffset.UtcNow) |> ok
                                            store.ActivateWorktree(id, DateTimeOffset.UtcNow) |> ok
                                            Task.FromResult(Ok wt)

                                    let discard (wt: WorktreeRef) =
                                        if wt.id = "first" then
                                            raise (IOException "discard fault")

                                        store.MarkUnclaimedWorktreeForReclaim(wt.id, DateTimeOffset.UtcNow) |> ok
                                        Expect.isTrue (store.RemoveReclaimedWorktree wt.id) "second row removed"
                                        Task.FromResult(Ok())

                                    let specs =
                                        [ "first"; "second"; "third" ]
                                        |> List.map (inlineSpec >> GroupMemberSpec.InlineAgent)

                                    try
                                        let! _ =
                                            GroupCommands.create
                                                service.Host
                                                acquire
                                                discard
                                                prepare
                                                "team"
                                                specs
                                                CancellationToken.None

                                        failtest "cleanup failure must reach the caller"
                                    with :? IOException as failure ->
                                        Expect.stringContains failure.Message "first" "failed tree is identified"

                                        Expect.stringContains
                                            failure.Message
                                            "discard fault"
                                            "original cause is retained"

                                    Expect.isNone
                                        (store.GetWorktree "second")
                                        "a throwing discard cannot strand the next checkout"
                                })
                    })

            testCaseTask "sixteen maximal escaped approvals fit in group subscription and update frames"
            <| fun () ->
                withDirectory "group-question-budget-" (fun work ->
                    task {
                        let root = Directory.CreateDirectory(Path.Combine(work, "data")).FullName
                        use store = Store.Open(Config.storeDirectory root)

                        let config =
                            """{"permissions":{"mode":"default","escalation":"ask","ask":["group_post"]}}"""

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
                                                        service.Store,
                                                        { settings work with
                                                            tools = Set.singleton BuiltInTool.GroupPost
                                                        }
                                                    )
                                                    |> ok

                                                session, sessionSpec session $"worker%d{i}"
                                        ]

                                    let! opened =
                                        ask service (GroupRequest.Create("Approvals", List.map snd sessions))

                                    let receipt = ServerFrame.Reply("create", HostReply.Group(opened))
                                    let wire = Protocol.encode receipt

                                    Expect.isLessThan
                                        (Encoding.UTF8.GetByteCount wire)
                                        160
                                        "save receipt carries just the group ID"

                                    Expect.equal
                                        (ClientProtocol.readFrame ClientLimits.maxObjectUtf8Bytes wire)
                                        (Ok receipt)
                                        "receipt round trip"

                                    let! group = readSaved service opened

                                    let! _ =
                                        ask
                                            service
                                            (GroupRequest.Post(
                                                group.group_id,
                                                "@all",
                                                Galatea.Protocol.GroupDispatch.All
                                            ))

                                    let current () =
                                        service
                                            .GroupRequest(
                                                "subscribe",
                                                GroupRequest.Subscribe(Some group.group_id),
                                                (fun _ -> failtest "read only"),
                                                CancellationToken.None
                                            )
                                            .GetAwaiter()
                                            .GetResult()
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
                                                            (service.ReadDetail session.id).Value.question.Value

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
                                        (ServerFrame.Event(HostEvent.GroupUpdated full)
                                         |> Protocol.encode
                                         |> Encoding.UTF8.GetByteCount)
                                        ClientLimits.maxObjectUtf8Bytes
                                        "the original approvals would exceed the wire limit"

                                    for notification in
                                        [
                                            ServerFrame.Reply(
                                                "subscribe",
                                                HostReply.Group(GroupReply.Subscribed(Some projected))
                                            )
                                            ServerFrame.Event(HostEvent.GroupUpdated projected)
                                        ] do
                                        let encoded = (NotificationLine.encode notification).bytes

                                        Expect.isLessThan
                                            (encoded.Length - 1)
                                            (ClientLimits.maxObjectUtf8Bytes / 2)
                                            "sixteen previews leave ample space under the line limit"

                                        Expect.equal
                                            (ClientProtocol.readFrame
                                                ClientLimits.maxObjectUtf8Bytes
                                                (Encoding.UTF8.GetString(encoded.Span)))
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
                                    let group = savedId opened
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
                                        | other -> failtestf "Expected History, got %O" other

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

                        let data, alpha, beta = directory "data", directory "alpha", directory "beta"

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
                                                workspace = InlineWorkspace.DirRw(AbsolutePath.create workdir)
                                                is_coordinator = false
                                            }

                                    let! opened =
                                        ask
                                            service
                                            (GroupRequest.Create(
                                                "Hubs",

                                                [ coding "alpha" alpha; coding "beta" beta ]
                                            ))

                                    let! group = readSaved service opened

                                    let! _ =
                                        ask
                                            service
                                            (GroupRequest.Post(
                                                group.group_id,
                                                "@all",
                                                Galatea.Protocol.GroupDispatch.All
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
                                        let (SessionId id) = request.messages.Head.session

                                        let policy =
                                            Sandbox.policy
                                                ""
                                                (ShellAccess.Workspace NetworkAccess.Offline)
                                                data
                                                own
                                                request.messages.Head.session
                                                (None, [])
                                                []
                                            |> ok

                                        let binds = Sandbox.bubblewrapArguments policy [] |> List.windowed 3
                                        Expect.contains binds [ "--bind"; own; own ] "the current workdir is writable"

                                        Expect.isFalse
                                            (List.contains [ "--bind"; other; other ] binds)
                                            "the peer's workdir stays read-only"

                                        Expect.contains
                                            binds
                                            [ "--bind"; Path.Combine(root, "data-tmp", id); "/tmp" ]
                                            "each member gets its own temporary directory"

                                        if HostFilePath.within "/tmp" data then
                                            Expect.isFalse
                                                (binds |> List.exists (List.contains data))
                                                "private /tmp keeps Galatea data hidden"
                                        else
                                            Expect.contains
                                                binds
                                                [ "--tmpfs"; data; "--remount-ro" ]
                                                "Galatea data remains hidden"
                                })
                    })

        ]

let private restoreStartup =
    testCaseTask "frozen v10 restore and exclusive host startup agree on lineage and recover marked root directories"
    <| fun () ->
        withDirectory "root-startup" (fun directory ->
            task {
                let archive = Directory.CreateDirectory(Path.Combine(directory, "archive")).FullName
                let app = Path.Combine(directory, "host")
                let target = Config.storeDirectory app
                let database = Path.Combine(archive, "galatea.sqlite")

                do
                    use compressed =
                        File.OpenRead(
                            Path.Combine(__SOURCE_DIRECTORY__, "..", "Galatea.Agent.Tests", "Golden", "v10.sqlite.gz")
                        )

                    use input =
                        new Compression.GZipStream(compressed, Compression.CompressionMode.Decompress)

                    use output = File.Create database
                    input.CopyTo output

                let change sql =
                    use connection = new SqliteConnection($"Data Source={database};Pooling=False")
                    connection.Open()
                    use command = connection.CreateCommand()
                    command.CommandText <- sql
                    command.ExecuteNonQuery() |> ignore
                    connection.Close()
                    File.Delete(Path.Combine(archive, "manifest.sha256"))
                    BackupFiles.writeManifest archive

                change
                    "INSERT INTO sessions(id,parent_id,root_id,settings,spent,created_at,last_activity_at,origin_turn_id) SELECT 'child',id,id,settings,spent,created_at,last_activity_at,head_id FROM sessions"

                let start () =
                    TestAgentBackend.withClient
                        (factory [] (fun _ _ _ -> failtest "no model"))
                        app
                        (fun _ _ -> Task.FromResult(Ok()))
                        CancellationToken.None

                Directory.CreateDirectory target |> ignore
                File.WriteAllText(Config.configurationPath app, "{}")
                let installed = Path.Combine(target, "galatea.sqlite")

                for invalid in
                    [
                        "origin_turn_id=NULL"
                        "origin_turn_id=(SELECT head_id FROM sessions WHERE id='golden'),selector='child'"
                    ] do
                    change $"UPDATE sessions SET {invalid} WHERE id='child'"
                    let refusal = Error "Invalid stored Session lineage."

                    Expect.equal
                        (Maintenance.restore app archive)
                        refusal
                        "invalid restore never publishes its database"

                    Expect.isEmpty (Directory.GetFileSystemEntries target) "restore target remains retryable"
                    File.Copy(database, installed)
                    let! refused = start ()
                    Expect.equal refused refusal "same corrupt rows fail through host startup"
                    File.Delete installed

                change "UPDATE sessions SET selector=NULL WHERE id='child'"
                change "UPDATE tasks SET state='{}' WHERE done=0"
                let refusal = Error "Invalid stored union tag."
                Expect.equal (Maintenance.restore app archive) refusal "invalid unfinished task rejected"
                Expect.isEmpty (Directory.GetFileSystemEntries target) "unstartable database was never published"
                File.Copy(database, installed)
                let! refused = start ()
                Expect.equal refused refusal "Host rejects the same unfinished task"
                File.Delete installed
                change """UPDATE tasks SET state='{"WaitingForPermission":["/work"]}' WHERE done=0"""

                let originalIdentity =
                    use source = Store.Open archive
                    source.StoreId

                Maintenance.restore app archive |> ok
                let folder name = Path.Combine(target, "sessions", name)
                let payload path = Path.Combine(path, "payload")

                let stagePath, marker =
                    use store = Store.Open target
                    Expect.notEqual store.StoreId originalIdentity "restore starts a new command scope"
                    let stage = store.StageSession()

                    for name in [ "uncommitted"; "golden" ] do
                        let moved = store.StageSession()
                        File.WriteAllText(payload moved.Path, name)
                        moved.Move(folder name)

                    stage.Path, (Directory.GetFiles stage.Path |> Array.exactlyOne |> Path.GetFileName)

                let emptyStage =
                    Directory.CreateDirectory(Path.Combine(folder ".staging", Guid.NewGuid().ToString("N")))

                Directory.CreateDirectory(folder "foreign") |> ignore
                File.WriteAllText(payload (folder "foreign"), "foreign")
                Store.Validate target
                Expect.isTrue (Directory.Exists stagePath) "validation leaves staging untouched"
                let! started = start ()
                Expect.isOk started "host starts from the repaired restore"
                Expect.isFalse (Directory.Exists emptyStage.FullName) "stage abandoned before marker creation removed"
                Expect.isFalse (Directory.Exists stagePath) "abandoned stage removed"
                Expect.isFalse (Directory.Exists(folder "uncommitted")) "uncommitted move removed"
                Expect.equal (File.ReadAllText(payload (folder "golden"))) "golden" "committed payload retained"
                Expect.isFalse (File.Exists(Path.Combine(folder "golden", marker))) "committed marker cleared"
                Expect.equal (File.ReadAllText(payload (folder "foreign"))) "foreign" "foreign files preserved"
            })

let private recoverAutoCloseWorktree =
    testCaseTask "startup reports one-shot replies and finishes clean and dirty worktree seals"
    <| fun () ->
        withDirectory "auto-close-startup" (fun directory ->
            task {
                let data = Path.Combine(directory, "data")
                let repo = Directory.CreateDirectory(Path.Combine(directory, "repo")).FullName
                let git = Galatea.GitFixture.run repo
                git [ "init"; "-q" ]
                File.WriteAllText(Path.Combine(repo, "base"), "baseline")
                git [ "add"; "base" ]

                git
                    [
                        "-c"
                        "user.name=Fixture"
                        "-c"
                        "user.email=fixture@example.invalid"
                        "commit"
                        "-qm"
                        "base"
                    ]

                Directory.CreateDirectory data |> ignore
                File.WriteAllText(Config.configurationPath data, "{}")
                let storeDirectory = Config.storeDirectory data
                let now = DateTimeOffset.UtcNow
                let cancellation = CancellationToken.None

                let! parentId, children =
                    task {
                        use store = Store.Open storeDirectory

                        let settings =
                            {
                                providerProfile = None
                                model = "fixture"
                                effort = None
                                instructions = None
                                profile = None
                                rawPrompt = false
                                workspace = Workspace.Dir(repo, WorkspaceAccess.ReadWrite)
                                extraDirs = []
                                tools = Set.empty
                                mode = PermissionMode.Default
                                escalation = EscalationPolicy.Ask
                            }

                        let parent =
                            store.CreateSession(settings, SessionLineage.Root None, None, now) |> ok

                        let origin = store.Append(parent.id, MessageBody.Notice "Delegate.", now).message.id
                        let children = ResizeArray<_>()

                        for dirty in [ false; true ] do
                            let! acquired =
                                WorktreeHost.acquireWorktree data store store.ReserveWorktree repo cancellation

                            let tree = ok acquired

                            let child =
                                store.SeedAgentChild(
                                    { settings with
                                        workspace = Workspace.Worktree(tree, WorkspaceAccess.ReadWrite)
                                    },
                                    parent.id,
                                    origin,
                                    "Produce a reply.",
                                    now,
                                    SpawnContext.Fresh,
                                    autoClose = true
                                )
                                |> ok

                            if dirty then
                                File.WriteAllText(Path.Combine(tree.path, "edited"), "retained")

                            store.AttachQueued child.id |> ignore
                            let answer = if dirty then "dirty reply" else "clean reply"

                            store.Append(
                                child.id,
                                MessageBody.Assistant
                                    {
                                        model = "fixture"
                                        parts = [ Part.Text answer ]
                                        calls = []
                                        reasoning = None
                                        native = None
                                        usage = Usage.zero
                                        stop = StopReason.Natural
                                    },
                                now
                            )
                            |> ignore

                            Expect.isFalse (store.Session child.id).Value.closed "crash occurs before auto-close"

                            Expect.equal
                                (store.GetWorktree tree.id).Value.state
                                WorktreeState.Active
                                "checkout is still active"

                            children.Add(child.id, tree, dirty, answer)

                        Expect.hasLength (store.Log parent.id) 1 "parent has not received either reply"
                        return parent.id, List.ofSeq children
                    }

                let check () =
                    use store = Store.Open storeDirectory
                    let parent = store.Log parentId

                    for child, tree, dirty, answer in children do
                        Expect.isTrue (store.Session child).Value.closed "startup closed the finished child"

                        let reports =
                            parent
                            |> List.choose (fun stored ->
                                match stored.message.body with
                                | MessageBody.Input(Source.Peer(PeerOrigin.Session id), parts) when id = child ->
                                    Some parts
                                | _ -> None)

                        Expect.equal reports [ [ Part.Text answer ] ] "one durable parent report"
                        let row = (store.GetWorktree tree.id).Value

                        if dirty then
                            Expect.equal row.state WorktreeState.Sealed "dirty checkout remains sealed"
                            Expect.isSome row.diffSummary "startup completed the diff capture"
                            Expect.isTrue (File.Exists(Path.Combine(tree.path, "edited"))) "dirty edit survives"
                        else
                            Expect.equal row.state WorktreeState.Reclaimed "clean checkout automatically reclaimed"
                            Expect.isFalse (Directory.Exists tree.path) "clean Git checkout removed"

                for _ in 1..2 do
                    let! started =
                        TestAgentBackend.withClient
                            (factory [] (fun _ _ _ -> failtest "startup must not replay the model"))
                            data
                            (fun _ _ ->
                                check ()
                                Task.FromResult(Ok()))
                            cancellation

                    Expect.isOk started "real socket host starts after recovery"
            })

let private subscriptionBoundary =
    testCaseTask "socket Group subscription cuts old state at capture and retains subsequent edits"
    <| fun () ->
        withDirectory "group-cut" (fun root ->
            task {
                use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                let ready = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                use transport = SocketInput.create root 1 ready.SetResult deadline.Token
                use store = Store.Open(Config.storeDirectory root)
                let configuration = ClientSettings.State(root, Config.parse "{}" |> ok)

                let! services =
                    factory [] (fun _ _ _ -> failtest "no model") root configuration deadline.Token

                use! service =
                    AgentService.Open(root, configuration, store, transport, ok services, CancellationToken.None)

                let gid = GroupId "group"
                service.Host.CreateGroup(gid, "initial", []) |> ok |> ignore

                let rename title =
                    service.Host.EditGroup(
                        gid,
                        {
                            title = Some title
                            clearCoordinator = false
                            archived = None
                            members = []
                        }
                    )
                    |> ok
                    |> ignore

                let editing =
                    TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously)

                let capture target =
                    let snapshot = service.SubscribeGroup target
                    use started = new ManualResetEventSlim()

                    let edit =
                        Task.Run(fun () ->
                            started.Set()
                            rename "three")

                    started.Wait(deadline.Token)
                    editing.SetResult edit
                    snapshot

                rename "one"
                rename "two"

                let server =
                    transport.Run(
                        {
                            sessionSnapshot = fun _ target -> target, None
                            groupSnapshot = capture
                            request = ClientHandlers.respond (AgentRequests.handle service)
                            snapshots =
                                fun () ->
                                    [
                                        ServerFrame.Event(
                                            HostEvent.Host
                                                {
                                                    storeId = "fixture"
                                                    instance = transport.Instance

                                                }
                                        )
                                    ]
                            failed = ExceptionDispatchInfo.Throw
                            stop = deadline.Cancel
                        }
                    )

                try
                    do! ready.Task.WaitAsync(deadline.Token)

                    let! attached = SocketClientConnection.AttachRunning(root, deadline.Token)

                    let client = ok attached

                    let! sent =
                        client.Send(Request.Group("sub", GroupRequest.Subscribe(Some "group")), deadline.Token)

                    sent |> ok

                    let read () =
                        task {
                            let! value = client.Read deadline.Token
                            return value |> Option.get |> ok
                        }

                    let! greeting = read ()

                    Expect.equal
                        greeting
                        (ServerFrame.Event(
                            HostEvent.Host
                                {
                                    storeId = "fixture"
                                    instance = transport.Instance

                                }
                        ))
                        "host handshake"

                    let! snapshot = read ()
                    let! update = read ()

                    match snapshot, update with
                    | ServerFrame.Reply("sub", HostReply.Group(GroupReply.Subscribed(Some current))),
                      ServerFrame.Event(HostEvent.GroupUpdated next) ->
                        Expect.equal
                            (current.title, next.title)
                            ("two", "three")
                            "pre-capture updates cannot roll back the snapshot"

                        Expect.equal current.latest_seq next.latest_seq "metadata edits can share a timeline sequence"
                    | other -> failtestf "Unexpected subscription stream %O" other

                    let! edit = editing.Task.WaitAsync deadline.Token
                    do! edit.WaitAsync deadline.Token
                    do! client.Close()
                finally
                    deadline.Cancel()

                let! stopped = server
                Expect.isOk stopped "socket closed"
            })

let private ordering =
    testCaseTask "explicit, broadcast and Continue dispatch share one history"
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

                            let gid = savedId opened

                            let post text dispatch =
                                task {
                                    let! _ = ask service (GroupRequest.Post(gid, text, dispatch))

                                    do! drain service
                                }

                            do! post "together" Galatea.Protocol.GroupDispatch.All
                            do! post "targeted" (Galatea.Protocol.GroupDispatch.Handles [ "first" ])
                            let! _ = ask service (GroupRequest.Continue gid)
                            do! drain service
                            let! page = ask service (GroupRequest.History(gid, None))
                            let rows = history page

                            Expect.equal
                                (rows |> List.skip 4 |> List.map (fun row -> row.sender.handle))
                                [ "first"; "second" ]
                                "explicit target and next speaker"

                            Expect.equal
                                (rows
                                 |> List.skip 1
                                 |> List.take 2
                                 |> List.map (fun row -> row.sender.handle)
                                 |> Set.ofList)
                                (set [ "first"; "second" ])
                                "both parallel recipients respond"
                        })
            })

let private admission =
    testCaseTask "member inspection, print admission, coordinator availability and standalone resumption"
    <| fun () ->
        withDirectory "group-admission" (fun work ->
            task {
                let directory = Directory.CreateDirectory(Path.Combine(work, "data")).FullName
                use store = Store.Open(Config.storeDirectory directory)

                do!
                    withService store directory (fun req _ _ -> Task.FromResult(reply req "done")) (fun service ->
                        task {
                            let a = service.Host.CreateSession(service.Store, settings work) |> ok
                            let b = service.Host.CreateSession(service.Store, settings work) |> ok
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

                            let gid = savedId opened

                            let direct requireIdle =
                                AgentRequests.handle
                                    service
                                    (Request.Message
                                        {
                                            id = requestId ()
                                            target = MessageTarget.Session sid
                                            text = "private"
                                            attachments = []
                                            non_interactive = false
                                            context_only = false
                                            json_schema = None
                                            command = None
                                            admission = requireIdle
                                        })
                                    CancellationToken.None

                            for idle in [ MessageAdmission.Default; MessageAdmission.RequireIdle None ] do
                                let! refused = direct idle
                                Expect.isError refused "interactive and print messages refused"

                            Expect.equal
                                (service.ReadDetail a.id).Value.group_id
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
                            let! resumed = direct (MessageAdmission.RequireIdle None)
                            Expect.isOk resumed "removal restores standalone print admission"
                            do! drain service
                            let other = BackendProjection.sessionText b.id

                            let! _ =
                                ask
                                    service
                                    (GroupRequest.Edit(
                                        gid,
                                        { patch with
                                            coordinator = Change.Set other
                                        }
                                    ))

                            service.Host.Close b.id
                            let! refused = coordinator ()
                            Expect.isError refused "closed coordinator refuses the original dispatch"

                            Expect.isEmpty
                                (service.Store.GroupHistory(GroupId gid, 0L, 100))
                                "failed posts do not reach the timeline"
                        })
            })

let private blockedGit =
    let shim realGit =
        $$"""#!/bin/sh
bin=${0%/*}
case " $* " in
  *" read-tree "*) phase=checkout ;;
  *" --path-format=absolute --git-common-dir "*) phase=probe ;;
  *) exec {{realGit}} "$@" ;;
esac
if [ "$phase" = checkout ] && [ -f "$bin/first" ]; then
    rm "$bin/first"
    exec {{realGit}} "$@"
fi
if [ -f "$bin/$phase" ]; then
    touch "$bin/entered-$phase"
    while [ -f "$bin/$phase" ]; do sleep 0.02; done
    if [ -f "$bin/fail" ]; then exit 1; fi
fi
exec {{realGit}} "$@"
"""

    testSequenced (
        testCaseTask "a blocked group checkout and wake probe leave unrelated message admission live"
        <| fun () ->
            withDirectory "group-git-admission" (fun temp ->
                task {
                    let folder name =
                        Directory.CreateDirectory(Path.Combine(temp, name)).FullName

                    let repo, data, bin = folder "repo", folder "data", folder "bin"
                    let git = Galatea.GitFixture.run repo
                    git [ "init"; "-q" ]

                    git
                        [
                            "-c"
                            "user.name=Fixture"
                            "-c"
                            "user.email=test@example.invalid"
                            "commit"
                            "--allow-empty"
                            "-qm"
                            "base"
                        ]

                    let prior = Environment.GetEnvironmentVariable("PATH") |> nonNull

                    let marker name = Path.Combine(bin, name)
                    File.WriteAllText(marker "git", shim (Galatea.GitFixture.quotedGitPath prior))

                    File.SetUnixFileMode(
                        marker "git",
                        UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                    )

                    use store = Store.Open(Config.storeDirectory data)

                    try
                        Environment.SetEnvironmentVariable("PATH", bin + string Path.PathSeparator + prior)

                        let configure (services: Services) =
                            let tool: ToolAdapter =
                                {
                                    spec =
                                        {
                                            name = "added_during_checkout"
                                            description = "fixture"
                                            schema = "{}"
                                        }
                                    source = ToolSource.Local "fixture"
                                    effect = ToolEffect.ReadOnly
                                    requiresWorkspace = true
                                    inlineWait = fun _ -> ToolInlineWait.Background
                                    target = fun _ _ -> Ok(Target.Path repo)
                                    run = fun _ _ _ -> failtest "unused"
                                }

                            let next = ToolSnapshot.defaults [ tool ]

                            let mutable snapshot = services.tools.snapshot ()

                            let live =
                                { services.tools with
                                    snapshot = fun () -> snapshot
                                    reload =
                                        fun host _ _ ->
                                            let drained, changed =
                                                host.ReplaceToolSnapshot(
                                                    [],
                                                    fun () ->
                                                        snapshot <- next
                                                        host.SyncRootTools(Set.add tool.spec.name)
                                                )

                                            task {
                                                do! drained
                                                return Ok([], changed)
                                            }
                                }

                            { services with tools = live }

                        do!
                            withConfiguredService
                                configure
                                "{}"
                                store
                                data
                                (fun req _ _ -> Task.FromResult(reply req "done"))
                                (fun service ->
                                    task {
                                        let a = service.Host.CreateSession(service.Store, settings repo) |> ok
                                        let b = service.Host.CreateSession(service.Store, settings repo) |> ok

                                        let sendId id (session: Session) =
                                            AgentRequests.handle
                                                service
                                                (Request.Message
                                                    {
                                                        id = id
                                                        target =
                                                            MessageTarget.Session(
                                                                BackendProjection.sessionText session.id
                                                            )
                                                        text = "ordinary"
                                                        attachments = []
                                                        non_interactive = false
                                                        context_only = false
                                                        json_schema = None
                                                        command = None
                                                        admission = MessageAdmission.Default
                                                    })
                                                CancellationToken.None

                                        let send session = sendId (requestId ()) session
                                        let! committed = sendId "replay" a
                                        Expect.isOk committed "message accepted before checkout"
                                        do! drain service
                                        let prefix = store.Path a.id

                                        let receipt () =
                                            task {
                                                match! (send b).WaitAsync(TimeSpan.FromSeconds 3.) with
                                                | Ok(ServerFrame.Reply(_, HostReply.Accepted(_, sid, _, _))) ->
                                                    Expect.equal
                                                        sid
                                                        (BackendProjection.sessionText b.id)
                                                        "B receives its own receipt before Git resumes"
                                                | other -> failtestf "Expected receipt for B: %O" other
                                            }

                                        let command =
                                            GroupRequest.Create(
                                                "team",
                                                [
                                                    sessionSpec a "reader"
                                                    GroupMemberSpec.InlineAgent
                                                        { inlineSpec "prepared" with
                                                            workspace =
                                                                InlineWorkspace.Worktree(AbsolutePath.create repo)
                                                        }
                                                    GroupMemberSpec.InlineAgent
                                                        { inlineSpec "writer" with
                                                            workspace =
                                                                InlineWorkspace.Worktree(AbsolutePath.create repo)
                                                        }
                                                ]
                                            )

                                        for cancel in [ false; true ] do
                                            File.WriteAllText(marker "first", "")
                                            File.WriteAllText(marker "checkout", "")
                                            use lifetime = new CancellationTokenSource()

                                            let pending =
                                                AgentRequests.handle
                                                    service
                                                    (Request.Group(requestId (), command))
                                                    lifetime.Token

                                            try
                                                do!
                                                    eventually 5. "Git entered checkout" (fun () ->
                                                        File.Exists(marker "entered-checkout"))

                                                do! receipt ()
                                                let! replay = sendId "replay" a

                                                Expect.equal
                                                    replay
                                                    committed
                                                    "checkout preserves the accepted receipt"

                                                let! canceled =
                                                    AgentRequests.handle
                                                        service
                                                        (Request.Control(
                                                            requestId (),
                                                            ControlRequest.Cancel(
                                                                BackendProjection.sessionText a.id,
                                                                None
                                                            )
                                                        ))
                                                        CancellationToken.None

                                                Expect.isOk canceled "cancel bypasses checkout admission"
                                                let! refused = send a
                                                Expect.isError refused "conflicting member admission is refused"

                                                let! deleting =
                                                    service.DeleteSession(BackendProjection.sessionText a.id, true)

                                                Expect.equal
                                                    deleting
                                                    (Error DeleteSessionError.Stopping)
                                                    "group checkout refuses deletion"

                                                let! conflicting =
                                                    groupRequest
                                                        service
                                                        (requestId ())
                                                        (GroupRequest.Create("conflict", [ sessionSpec a "reader" ]))

                                                Expect.isError
                                                    conflicting
                                                    "another Group cannot reserve A during acquisition"

                                                if cancel then
                                                    lifetime.Cancel()
                                                else
                                                    File.WriteAllText(marker "fail", "")
                                            finally
                                                File.Delete(marker "checkout")

                                            if cancel then
                                                do!
                                                    throwsTask<OperationCanceledException>
                                                        (fun () -> task { let! _ = pending in () })
                                                        "checkout cancellation propagates"
                                            else
                                                let! refused = pending
                                                Expect.isError refused "git failure is reported"

                                            Expect.isEmpty (store.ListWorktrees()) "registration compensated"

                                            Expect.isEmpty
                                                (Directory.GetFileSystemEntries(WorktreeHost.root data |> ok))
                                                "checkout removed"

                                            File.Delete(marker "entered-checkout")
                                            File.Delete(marker "fail")

                                        File.WriteAllText(marker "checkout", "")
                                        let creating = ask service command

                                        try
                                            do!
                                                eventually 5. "checkout paused before tool reload" (fun () ->
                                                    File.Exists(marker "entered-checkout"))

                                            let! reloaded = service.ReloadSettings CancellationToken.None
                                            Expect.isOk reloaded "published the new tool set"
                                        finally
                                            File.Delete(marker "checkout")

                                        let! saved = creating

                                        let! savedGroup = readSaved service saved

                                        for member_ in
                                            savedGroup.members |> List.filter (fun m -> m.handle <> "reader") do
                                            let tools =
                                                (store.Session(SessionId member_.session_id)).Value.settings.tools

                                            Expect.contains
                                                tools
                                                "added_during_checkout"
                                                "inline member resolved current defaults"

                                        let gid = savedId saved
                                        File.WriteAllText(marker "probe", "")

                                        try
                                            let! _ =
                                                ask
                                                    service
                                                    (GroupRequest.Post(
                                                        gid,
                                                        "wake reader",
                                                        GroupDispatch.Handles [ "reader" ]
                                                    ))

                                            do!
                                                eventually 5. "Git entered wake probe" (fun () ->
                                                    File.Exists(marker "entered-probe"))

                                            do! receipt ()
                                            let! refused = send a
                                            Expect.isError refused "private input cannot enter a Group turn"

                                            let! changed =
                                                ask
                                                    service
                                                    (GroupRequest.Edit(
                                                        gid,
                                                        { patch with
                                                            members =
                                                                [
                                                                    GroupMemberEdit.SetMuted(
                                                                        BackendProjection.sessionText a.id,
                                                                        true
                                                                    )
                                                                ]
                                                        }
                                                    ))

                                            let! changedGroup = readSaved service changed

                                            Expect.isTrue
                                                (changedGroup.members
                                                 |> List.exists (fun m -> m.handle = "reader" && m.muted))
                                                "revocation commits while the wake is probing"
                                        finally
                                            File.Delete(marker "probe")

                                        do! drain service

                                        Expect.equal
                                            (store.Path a.id)
                                            prefix
                                            "the invalidated wake did not attach its stale input"
                                    })
                    finally
                        Environment.SetEnvironmentVariable("PATH", prior)
                })
    )

let tests =
    testList
        "collaboration"
        [
            profileTests
            profileServiceTests
            wireTests
            creationTests
            routingTests
            testList
                "integration"
                [
                    restoreStartup
                    recoverAutoCloseWorktree
                    admission
                    ordering
                    subscriptionBoundary
                    blockedGit
                ]
        ]
