module Galatea.App.TeamAcceptanceTests

open Galatea.Core
open System
open System.Collections.Concurrent
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Agent
open Galatea.App.Backend
open Galatea.App.Common
open Galatea.App.Fixtures
open Galatea.App.Tools
open Galatea.App.Transport
open Galatea.Protocol

let private call id name arguments : ToolCall =
    {
        id = id
        name = name
        arguments = TestJson.text arguments
    }

let private shell id command =
    call id "shell" (TestJson.objectValue [ "command", box (command) ])

let private withTeamAsync respond body =
    withDirectory "galatea-team-" (fun temp ->
        task {
            let repo = Directory.CreateDirectory(Path.Combine(temp, "repo")).FullName
            let git = Galatea.GitFixture.run repo
            git [ "init"; "-q" ]
            File.WriteAllText(Path.Combine(repo, "baseline"), "shared")
            git [ "add"; "baseline" ]

            git
                [
                    "-c"
                    "user.name=Fixture"
                    "-c"
                    "user.email=fixture@example.invalid"
                    "commit"
                    "-qm"
                    "baseline"
                ]

            let data = Directory.CreateDirectory(Path.Combine(temp, "data")).FullName

            let json =
                """{"providers":{"fake":{"kind":"openai","key_env":"GALATEA_TEST_UNUSED"}},"model":{"provider":"fake","model":"fixture"},"permissions":{"mode":"bypass"}}"""

            File.WriteAllText(Path.Combine(data, "config.json"), json)
            let config = Config.parse json |> ok
            let configuration = ClientSettings.State(data, config)
            use store = Store.Open(Config.storeDirectory data)

            use transport =
                SocketInput.create data HostLimits.maxClients ignore CancellationToken.None

            let! composed = Composition.services data configuration CancellationToken.None

            let adapter =
                {
                    stream =
                        fun request _ ct ->
                            task {
                                let! calls = respond repo request ct

                                return
                                    Ok
                                        {
                                            model = request.settings.model
                                            parts = [ Part.Text "reply" ]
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
                            }
                }

            let errors = ConcurrentQueue<exn>()

            use! service =
                AgentService.Open(
                    data,
                    configuration,
                    store,
                    transport,
                    { ok composed with
                        model = fun _ _ -> adapter
                    },
                    CancellationToken.None
                )

            let settings =
                {
                    providerProfile = Config.ModelBindings().Snapshot config.model
                    model = "fixture"
                    effort = None
                    instructions = None
                    profile = None
                    rawPrompt = false
                    workspace = Workspace.Dir(repo, WorkspaceAccess.ReadWrite)
                    extraDirs = []
                    tools = service.RootToolNames
                    mode = PermissionMode.Bypass
                    escalation = EscalationPolicy.Auto
                }

            let root = service.Host.CreateSession(service.Store, settings) |> ok

            let send (id: SessionId) text =
                task {
                    service.Host.Send(id, [ Part.Text text ]) |> ok |> ignore

                    do!
                        eventually 20. "host and Group deliveries settle" (fun () ->
                            service.TrySealIfDrained(fun () -> true))
                }

            let request req =
                task {
                    let wire =
                        ClientProtocol.encode req
                        |> Protocol.decode 1048576
                        |> Result.defaultWith (fun err -> failtestf "%O" err)

                    let! reply = AgentRequests.handle service wire CancellationToken.None
                    let decoded = Protocol.encode (ok reply) |> ClientProtocol.readFrame 1048576 |> ok
                    Expect.isTrue (Response.matches wire decoded) "correlated wire reply"
                    return decoded
                }

            do! body data repo root store service send request
            Expect.isEmpty errors "host completed without a background failure"
        })

let private withTeam respond body =
    withTeamAsync (fun repo request _ -> Task.FromResult(respond repo request)) body

let private prompt (request: ModelRequest) =
    match (List.last request.messages).body with
    | MessageBody.Input(Source.User, [ Part.Text text ])
    | MessageBody.Input(Source.Peer(PeerOrigin.Session _), [ Part.Text text ]) -> Some text
    | _ -> None

let private receipt (store: Store) session callId =
    store.Path session
    |> List.pick (fun message ->
        match message.body with
        | MessageBody.Result(id, TaskReply.Finished(Outcome.Returned [ Part.Text text ])) when id = callId ->
            use json = System.Text.Json.JsonDocument.Parse text
            Some(json.RootElement.Clone())
        | _ -> None)

let private writers =
    testCaseTask "two isolated writers and a fresh blind reviewer expose multi-round edits and verified shell results"
    <| fun () ->
        let mutable writerSession = ""
        let mutable reviewId = ""
        let mutable reviewMemoryPath = ""
        let mutable siblingPath = ""
        let reviewerRequests = ConcurrentQueue<ModelRequest>()

        let respond repo req =
            match prompt req with
            | Some "write candidates" ->
                [
                    for name in [ "alpha"; "beta" ] ->
                        call
                            name
                            "agent_spawn"
                            (TestJson.objectValue
                                [
                                    "prompt", box (name)
                                    "context", box ("fresh")
                                    "workspace", box ("worktree")
                                ])
                ]
            | Some("alpha" | "beta" as name) ->
                [
                    shell
                        "write"
                        ("test -w . && test ! -w .git && test ! -w '"
                         + repo
                         + "/.git' && printf tested > "
                         + name)
                    call
                        "outside"
                        "write"
                        (TestJson.objectValue
                            [ "path", box (Path.Combine(repo, "outside")); "content", box ("forbidden") ])
                ]
            | Some "send follow-up" ->
                [
                    call
                        "send"
                        "agent_send"
                        (TestJson.objectValue [ "session", box (writerSession); "message", box ("write follow-up") ])
                ]
            | Some "write follow-up" -> [ shell "second-write" "printf tested > follow-up" ]
            | Some "close writer" ->
                [
                    call
                        "close"
                        "agent_manage"
                        (TestJson.objectValue [ "session", box (writerSession); "action", box ("close") ])
                ]
            | Some "review candidate" ->
                [
                    call
                        "review"
                        "agent_spawn"
                        (TestJson.objectValue
                            [
                                "prompt", box ("inspect")
                                "context", box ("fresh")
                                "workspace", box ("readonly_worktree")
                                "worktree_id", box (reviewId)
                                "auto_close", box (false)
                            ])
                ]
            | Some "inspect" ->
                reviewerRequests.Enqueue req

                [
                    shell
                        "verify"
                        ($"test -f alpha && test ! -e '%s{siblingPath}/beta' && test ! -w . && ! touch forbidden")
                    shell "failure" "exit 1"
                    call
                        "timeout"
                        "shell"
                        (TestJson.objectValue [ "command", box ("sleep 5"); "timeout_ms", box (150) ])
                    call "read-checkout" "read" (TestJson.objectValue [ "path", box "alpha" ])
                    call "read-memory" "read" (TestJson.objectValue [ "path", box reviewMemoryPath ])
                ]
            | Some "inspect facts" ->
                [
                    call
                        "query"
                        "session_query"
                        (JsonElement.Parse
                            """{"sql":"SELECT call_id, facts->>'exitCode' AS exit_code, facts->>'timedOut' AS timed_out FROM tasks WHERE call_id IN ('verify','failure','timeout') ORDER BY call_id"}""")
                    call
                        "writer-query"
                        "session_query"
                        (TestJson.objectValue
                            [
                                "sql",
                                box (
                                    ($"SELECT owner_session_id, id, diff_summary FROM worktrees WHERE id = '%s{reviewId}'")
                                )
                            ])
                ]
            | _ -> []

        let release =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        let gated repo req (ct: CancellationToken) =
            task {
                if prompt req = Some "alpha" then
                    do! release.Task.WaitAsync(ct)

                return respond repo req
            }

        withTeamAsync gated (fun data repo root store service send request ->
            task {
                let writing = send root.id "write candidates"

                try
                    do!
                        eventually 10. "spawn receipt arrives before the writer finishes" (fun () ->
                            store.Path root.id
                            |> List.exists (fun m ->
                                match m.body with
                                | MessageBody.Result("alpha", TaskReply.Finished _) -> true
                                | _ -> false))

                    let spawn = receipt store root.id "alpha"

                    let wt =
                        store.GetWorktree(nonNull (spawn.GetProperty("worktree_id").GetString()))
                        |> Option.get

                    Expect.equal wt.state WorktreeState.Active "active immediately after spawn"
                    Expect.isFalse (File.Exists(Path.Combine(wt.path, "alpha"))) "writer still waiting"
                finally
                    release.TrySetResult() |> ignore

                do! writing

                let writer name =
                    let spawn = receipt store root.id name

                    let text (key: string) =
                        spawn.GetProperty(key).GetString() |> nonNull

                    let child = SessionId(text "session_id")
                    let wt = store.GetWorktree(text "worktree_id") |> Option.get
                    Expect.equal wt.baseCommit (text "base_commit") "spawn baseline"
                    Expect.equal wt.state WorktreeState.Active "checkout stays active after first reply"
                    let write = store.Tasks child |> List.find (fun row -> row.callId = "write")

                    Expect.equal
                        write.facts
                        (Some(TaskFacts.Shell(Some 0, false)))
                        ($"sandboxed writer: {write.state}")

                    Expect.equal (File.ReadAllText(Path.Combine(wt.path, name))) "tested" "sandboxed writer succeeded"
                    child, wt.id, wt.baseCommit, wt.path

                let alpha, aid, aCommit, aPath = writer "alpha"
                let _, _, bCommit, bPath = writer "beta"
                Expect.equal aCommit bCommit "same baseline"
                Expect.notEqual aPath bPath "independent paths"

                for file in [ "alpha"; "beta"; "outside" ] do
                    Expect.isFalse (File.Exists(Path.Combine(repo, file))) "parent unchanged"

                Expect.isFalse (File.Exists(Path.Combine(bPath, "alpha"))) "the beta checkout contains no alpha file"
                siblingPath <- bPath
                writerSession <- BackendProjection.sessionText alpha
                do! send root.id "send follow-up"
                Expect.equal (File.ReadAllText(Path.Combine(aPath, "follow-up"))) "tested" "same checkout"
                do! send root.id "close writer"
                let closed = receipt store root.id "close"
                Expect.equal (closed.GetProperty("worktree_state").GetString()) "sealed" "close sealed writer"
                let diff = closed.GetProperty("diff_summary").GetString() |> nonNull

                for file in [ "alpha"; "follow-up" ] do
                    Expect.stringContains diff file "both rounds are recorded"

                reviewId <- aid
                let memory = ProjectMemory.forBoundWorkspace data aPath
                memory.Write "checkout review notes" |> ok
                reviewMemoryPath <- memory.Path
                do! send root.id "review candidate"
                let review = Seq.exactlyOne reviewerRequests
                Expect.equal review.messages.Length 1 "fresh reviewer receives just its independent assignment"
                Expect.stringContains review.instructions "checkout review notes" "checkout memory remains inline"
                Expect.isFalse (review.instructions.Contains memory.Path) "the memory path stays out of the prompt"

                Expect.equal
                    review.settings.workspace
                    (Workspace.Worktree((store.GetWorktree aid).Value.reference, WorkspaceAccess.ReadOnly))
                    "borrowed reviewer mount"

                do! send root.id "inspect facts"
                let tasks = store.Tasks root.id

                let child =
                    SessionId(nonNull ((receipt store root.id "review").GetProperty("session_id").GetString()))

                let reviewTasks = store.Tasks child

                let reviewState id =
                    (reviewTasks |> List.find (fun row -> row.callId = id)).state

                match reviewState "read-checkout" with
                | TaskState.Done(Outcome.Returned _) -> ()
                | other -> failtestf "expected a successful checkout read, got %O" other

                match reviewState "read-memory" with
                | TaskState.Done(Outcome.Denied reason) ->
                    Expect.stringContains
                        reason
                        "only their mounted worktree and Session files"
                        "blind-review boundary"
                | other -> failtestf "expected memory access to be denied, got %O" other

                let page id =
                    task {
                        let! reply =
                            request (
                                Request.ReadHistory(
                                    "facts",
                                    {
                                        session = BackendProjection.sessionText id
                                        view = HistoryReadView.Conversation ConversationQuery.empty
                                    }
                                )
                            )

                        match reply with
                        | ServerFrame.Reply(_, HostReply.History(_, HistoryReply.Conversation records)) ->
                            return records.tasks
                        | other -> return failtestf "unexpected history %O" other
                    }

                let! reviews = page child

                for id, code, timeout in [ "verify", Some 0, false; "failure", Some 1, false; "timeout", None, true ] do
                    let row = reviews |> List.find (fun row -> row.call_id = id)
                    Expect.equal row.facts (Some(TaskFactsSnapshot.Shell(code, timeout))) id

                let! listed = request (Request.Worktree("list", WorktreeRequest.List None))

                match listed with
                | ServerFrame.Reply(_, HostReply.Worktree(WorktreeReply.Listed(trees, None))) ->
                    let wt = trees |> List.find (fun wt -> wt.id = aid)

                    Expect.equal
                        (wt.owner_session, wt.status, wt.borrowers)
                        (Some writerSession, WorktreeStatus.Dirty, 1)
                        "writer and reviewer"

                    Expect.equal wt.diff_summary (Some diff) "both rounds in wire snapshot"
                | other -> failtestf "unexpected list %O" other

                match (tasks |> List.find (fun row -> row.callId = "query")).state with
                | TaskState.Done(Outcome.Returned [ Part.Text text ]) ->
                    use doc = System.Text.Json.JsonDocument.Parse text

                    let rows =
                        doc.RootElement.GetProperty("rows").EnumerateArray()
                        |> Seq.map _.GetRawText()
                        |> List.ofSeq

                    Expect.equal
                        rows
                        [ """["failure",1,0]"""; """["timeout",null,1]"""; """["verify",0,0]""" ]
                        "SQL facts"
                | other -> failtestf "query failed %O" other

                match (tasks |> List.find (fun row -> row.callId = "writer-query")).state with
                | TaskState.Done(Outcome.Returned [ Part.Text text ]) ->
                    use doc = System.Text.Json.JsonDocument.Parse text
                    let row = doc.RootElement.GetProperty("rows").EnumerateArray() |> Seq.exactlyOne

                    Expect.stringContains
                        (nonNull (row[0].GetString()))
                        (BackendProjection.sessionText alpha)
                        "SQL child Session"

                    Expect.equal (nonNull (row[1].GetString())) aid "SQL Worktree"
                    Expect.stringContains (nonNull (row[2].GetString())) "alpha" "SQL diff"
                | other -> failtestf "writer query failed %O" other

                let! refused =
                    service.WorktreeRequest(WorktreeRequest.Reclaim(WorktreeId.create aid), CancellationToken.None)

                Expect.isError refused "open reviewer protects the checkout"

                let! protectedApply =
                    service.WorktreeRequest(
                        WorktreeRequest.Apply(WorktreeId.create aid, AbsolutePath.create (repo), true),
                        CancellationToken.None
                    )

                Expect.isError protectedApply "open reviewer prevents apply with reclaim"
                Expect.isFalse (File.Exists(Path.Combine(repo, "alpha"))) "reclaim refusal precedes apply"
                service.Host.Close child
                let history = store.Path alpha

                let! reclaimed =
                    request (Request.Worktree("reclaim", WorktreeRequest.Reclaim(WorktreeId.create aid)))

                match reclaimed with
                | ServerFrame.Reply(_, HostReply.Worktree(WorktreeReply.Reclaimed wt)) ->
                    Expect.equal wt.status WorktreeStatus.Reclaimed "removed checkout"
                    Expect.equal wt.diff_summary (Some diff) "retained diff"
                | other -> failtestf "unexpected reclaim %O" other

                Expect.isFalse (Directory.Exists aPath) "removed from disk"
                Expect.equal (store.Path alpha) history "history intact"
            })

let private groupReceipt =
    function
    | ServerFrame.Reply(_, HostReply.Group(GroupReply.Saved id)) -> id
    | other -> failtestf "Expected a saved Group, got %O" other

let private readGroup request id =
    task {
        match! request (Request.Group("read-" + id, GroupRequest.Subscribe(Some id))) with
        | ServerFrame.Reply(_, HostReply.Group(GroupReply.Subscribed(Some group))) -> return group
        | other -> return failtestf "Expected a Group subscription, got %O" other
    }

let private onlyGroupMember request reply =
    task {
        let! group = readGroup request (groupReceipt reply)
        return group.group_id, List.exactlyOne group.members
    }

let private presetEffort =
    testCaseTask "an omitted preset effort inherits the project default and a saved clear survives relaunch"
    <| fun () ->
        withTeam (fun _ _ -> []) (fun data repo _ store _ _ request ->
            task {
                let project = Directory.CreateDirectory(Path.Combine(repo, ".galatea"))
                File.WriteAllText(Path.Combine(project.FullName, "config.json"), """{"reasoning_effort":"high"}""")
                let profiles = Directory.CreateDirectory(Path.Combine(data, "profiles"))
                File.WriteAllText(Path.Combine(profiles.FullName, "lead.md"), "---\nname: lead\n---\n")
                let presets = Directory.CreateDirectory(Path.Combine(data, "groups"))

                File.WriteAllText(
                    Path.Combine(presets.FullName, "template.json"),
                    """{"name":"template","title":"Team","members":[{"handle":"lead","workspace":"dir_rw","is_coordinator":true,"profile":"lead"}]}"""
                )

                let launch name =
                    request (
                        Request.Group(
                            name,
                            GroupRequest.CreateFromPreset(ProfileName.create name, AbsolutePath.create repo)
                        )
                    )

                let settings (member_: GroupMember) =
                    (store.Session(SessionId member_.session_id)).Value.settings

                let! opened = launch "template"
                let! group, lead = onlyGroupMember request opened
                Expect.equal (settings lead).effort (Some "high") "omitting the key inherits the project effort"
                Expect.equal (settings lead).instructions (Some "") "the profile supplies an empty system prompt"

                let clear =
                    { BindingRequest.empty with
                        reasoning_effort = Galatea.Protocol.Change.Clear
                    }

                let! _ =
                    request (Request.Control("clear", ControlRequest.Bind(lead.session_id, clear)))

                Expect.isNone (settings lead).effort "the source member explicitly cleared its effort"

                let! _ =
                    request (
                        Request.GroupPreset("save", GroupPresetRequest.SaveGroup(ProfileName.create "cleared", group))
                    )

                use saved =
                    JsonDocument.Parse(File.ReadAllText(Path.Combine(presets.FullName, "cleared.json")))

                let memberJson =
                    saved.RootElement.GetProperty("members").EnumerateArray() |> Seq.exactlyOne

                Expect.isFalse (fst (memberJson.TryGetProperty "role_prompt")) "empty prompt is omitted"

                Expect.equal
                    (memberJson.GetProperty("reasoning_effort").ValueKind)
                    JsonValueKind.Null
                    "saved JSON null"

                let! reopened = launch "cleared"
                let! _, clone = onlyGroupMember request reopened
                Expect.equal (settings clone).profile (Some "lead") "the saved member retains its profile"
                Expect.equal (settings clone).instructions (Some "") "relaunch uses the empty profile prompt"
                Expect.isNone (settings clone).effort "the saved clear overrides the same project default"
            })

let private presetDefaultPrompt =
    testCaseTask "an attached Root with default instructions keeps its prompt when launched from a saved Group"
    <| fun () ->
        withTeam (fun _ _ -> []) (fun _ repo root store service _ request ->
            task {
                let memberSpec =
                    GroupMemberSpec.ExistingSession(BackendProjection.sessionText root.id, Some "lead", false)

                let! opened =
                    request (Request.Group("attach", GroupRequest.Create("Team", [ memberSpec ])))

                let! group, _ = onlyGroupMember request opened

                let instructions id =
                    service.Host.PreviewRequest(id).Value.request.instructions

                let original = instructions root.id
                Expect.stringContains original "You are Galatea" "attached Root uses the default persona"

                let! _ =
                    request (
                        Request.GroupPreset("save", GroupPresetRequest.SaveGroup(ProfileName.create "ordinary", group))
                    )

                let! reopened =
                    request (
                        Request.Group(
                            "launch",
                            GroupRequest.CreateFromPreset(ProfileName.create "ordinary", AbsolutePath.create repo)
                        )
                    )

                let! _, member_ = onlyGroupMember request reopened
                let clone = (store.Session(SessionId member_.session_id)).Value
                Expect.notEqual clone.id root.id "the preset created a fresh Session"
                Expect.isNone clone.parent "cloned member is a Root"
                Expect.isNone clone.settings.profile "no profile"
                Expect.isNone clone.settings.instructions "no custom instructions"
                Expect.equal (instructions clone.id) original "model receives the same default instructions"
            })

let private team =
    testCaseTask "preset members keep distinct workspaces and delegate to private helpers"
    <| fun () ->

        let helperTools = ConcurrentQueue<Set<string>>()

        let respond _ (req: ModelRequest) =
            match (List.last req.messages).body with
            | MessageBody.Input(Source.Peer(PeerOrigin.Group _), [ Part.Text text ]) when
                text.EndsWith("delegate", StringComparison.Ordinal)
                ->
                [
                    call
                        "spawn"
                        "agent_spawn"
                        (JsonElement.Parse """{"prompt":"private assignment","context":"fork","workspace":"none"}""")
                ]
            | MessageBody.Input(Source.Peer(PeerOrigin.Session _), [ Part.Text "private assignment" ]) ->
                helperTools.Enqueue(req.tools |> List.map _.name |> Set.ofList)

                [
                    call "nested" "agent_spawn" (TestJson.objectValue [ "prompt", box ("grandchild") ])
                ]
            | _ -> []

        withTeam respond (fun data repo _ store service _ request ->
            task {
                let spec handle role workspace : GroupPresetMember =
                    {
                        handle = handle
                        is_coordinator = role
                        workspace = workspace
                        role_prompt = Some("Act as " + handle)
                        profile = None
                        provider = Some "fake"
                        model = Some(handle + "-model")
                        reasoning_effort = Galatea.Protocol.Change.Set "none"
                    }

                let preset =
                    {
                        name = "team"
                        title = "Team"

                        members =
                            [
                                spec "lead" true GroupWorkspace.DirRw
                                spec "architect" false GroupWorkspace.DirRo
                                spec "coder" false GroupWorkspace.Worktree
                            ]
                    }

                let! saved = request (Request.GroupPreset("save", GroupPresetRequest.Save preset))

                Expect.equal
                    saved
                    (ServerFrame.Reply("save", HostReply.GroupPreset(GroupPresetReply.Saved preset)))
                    "preset saved"

                Expect.isTrue (File.Exists(Path.Combine(data, "groups", "team.json"))) "plain JSON preset on disk"

                let! loaded =
                    request (Request.GroupPreset("get", GroupPresetRequest.Get(ProfileName.create preset.name)))

                Expect.equal
                    loaded
                    (ServerFrame.Reply("get", HostReply.GroupPreset(GroupPresetReply.Found preset)))
                    "preset roundtrip"

                let! created =
                    request (
                        Request.Group(
                            "create",
                            GroupRequest.CreateFromPreset(ProfileName.create preset.name, AbsolutePath.create repo)
                        )
                    )

                let! group = readGroup request (groupReceipt created)

                let! copied =
                    request (
                        Request.GroupPreset(
                            "copy",
                            GroupPresetRequest.SaveGroup(ProfileName.create "from-team", group.group_id)
                        )
                    )

                match copied with
                | ServerFrame.Reply("copy", HostReply.GroupPreset(GroupPresetReply.Saved snapshot)) ->
                    Expect.equal snapshot { preset with name = "from-team" } "saving the live Group preserves its team"
                | other -> failtestf "Could not save the live Group: %O" other


                let get handle =
                    group.members |> List.find (fun member_ -> member_.handle = handle)


                for spec in preset.members do
                    let member_ = get spec.handle
                    let session = (store.Session(SessionId member_.session_id)).Value

                    Expect.equal
                        (member_.is_coordinator, member_.workspace, session.settings.model)
                        (spec.is_coordinator, spec.workspace, spec.model.Value)
                        spec.handle

                    Expect.isNone session.parent "preset creates a Root"

                    Expect.isFalse
                        (service.ToolCatalog(session).ContainsKey "group_manage")
                        "roster edits are human-managed"

                    let! capabilities =
                        request (
                            Request.Settings(
                                "tools-" + spec.handle,
                                SettingsRequest.Capabilities(
                                    CapabilityQuery.create
                                        {
                                            session_id = Some member_.session_id
                                            profile = None
                                            query = ""
                                            cursor = None
                                            page_size = 100
                                        }
                                    |> Result.defaultWith (invalidArg "query")
                                )
                            )
                        )

                    match capabilities with
                    | ServerFrame.Reply(_, HostReply.Capabilities(page)) ->
                        Expect.isFalse
                            (page.entries
                             |> List.exists (fun entry -> Host.AutomaticToolNames.Contains entry.name))
                            "automatic grants are absent from /tools"
                    | other -> failtestf "Unexpected capability reply %O" other

                    let offered =
                        service.Host.PreviewRequest(session.id).Value.request.tools |> List.map _.name

                    Expect.contains offered "group_post" "members can post"
                    Expect.isFalse (List.contains "group_manage" offered) "no roster management tool"
                    Expect.contains offered "agent_spawn" "all Root members can delegate"

                    service.Host.PostGroupMessage(
                        GroupId group.group_id,
                        "delegate",
                        Galatea.Agent.GroupDispatch.Handles [ member_.handle ]
                    )
                    |> ok
                    |> ignore

                    do! eventually 20. "member and private helper settle" (fun () -> not (service.Host.Busy()))
                    let helper = store.DirectChildren session.id |> List.exactlyOne
                    Expect.isNone (store.GroupOf helper.id) "helper is private"
                    Expect.isEmpty (store.DirectChildren helper.id) "no grandchild"
                    let catalog = service.ToolCatalog helper
                    let received, offered = helperTools.TryDequeue()
                    Expect.isTrue received "private helper received its assignment"

                    for name in [ "group_post"; "group_read"; "agent_spawn"; "agent_send"; "agent_manage" ] do
                        Expect.isFalse
                            (helper.settings.tools.Contains name
                             || catalog.ContainsKey name
                             || offered.Contains name)
                            "helper capabilities"

                    match (store.Tasks helper.id |> List.exactlyOne).state with
                    | TaskState.Done(Outcome.Denied _) -> ()
                    | state -> failtestf "Expected nested spawn denial, got %O" state
            })

let private peerRelay =
    testCaseTask "a leadless Mention group can exchange more than six successive explicit wakes"
    <| fun () ->
        let mutable groupId = ""
        let mutable steps = 0

        let respond _ (req: ModelRequest) =
            match (List.last req.messages).body with
            | MessageBody.Input(Source.Peer(PeerOrigin.Group id), _) when id = GroupId groupId ->
                let step = Interlocked.Increment(&steps)

                [
                    if step <= 8 then
                        let next = if step % 2 = 1 then "@beta" else "@alpha"

                        call
                            "relay"
                            "group_post"
                            (TestJson.objectValue
                                [ "message", box ("Continue"); "wake", box ([ next ]); "wait", box (true) ])
                ]
            | _ -> []

        withTeam respond (fun _ _ root store _ _ request ->
            task {
                let specs =
                    [
                        GroupMemberSpec.ExistingSession(BackendProjection.sessionText root.id, Some "alpha", false)
                        for name in [ yield "beta"; for n in 1..16 -> "peer" + string<int> n ] do
                            GroupMemberSpec.InlineAgent
                                {
                                    handle = name
                                    role_prompt = Some name
                                    is_coordinator = false
                                    profile = None
                                    workspace = InlineWorkspace.None
                                    provider = None
                                    model = None
                                    reasoning_effort = Galatea.Protocol.Change.Keep
                                }
                    ]

                let! created = request (Request.Group("create", GroupRequest.Create("Peers", specs)))

                let! group = readGroup request (groupReceipt created)

                groupId <- group.group_id

                let! _ =
                    request (
                        Request.Group(
                            "start",
                            GroupRequest.Post(
                                groupId,
                                "@alpha start",
                                Galatea.Protocol.GroupDispatch.Handles [ "alpha" ]
                            )
                        )
                    )

                do!
                    eventually 20. "ninth peer turn completes" (fun () ->
                        Volatile.Read(&steps) = 9 && (store.GroupPendingWakes(GroupId groupId)).IsEmpty)

                let posts =
                    store.GroupHistory(GroupId groupId, 0L, 32)
                    |> List.filter (fun m -> m.content = "Continue")

                Expect.equal
                    (posts |> List.map _.handle)
                    [
                        for _ in 1..4 do
                            "alpha"
                            "beta"
                    ]
                    "ordinary peers alternate"
            })

let private creating =
    testCaseTask "startup preserves a dirty Creating tree, reclaims an empty reservation and rejects unsafe acquisition"
    <| fun () ->
        withDirectory "worktree-restart-" (fun root ->
            task {
                let data = Path.Combine(root, "data")
                let directory = Config.storeDirectory data
                let trees = WorktreeHost.root data |> ok

                let reference id =
                    {
                        id = id
                        repoRoot = root
                        path = Path.Combine(trees, id)
                        baseCommit = String.replicate 40 "a"
                    }

                let dirty = reference "dirty"
                let empty = reference "empty"

                do
                    use store = Store.Open directory

                    for tree in [ dirty; empty ] do
                        store.ReserveWorktree(tree, DateTimeOffset.UtcNow) |> ok
                        Directory.CreateDirectory tree.path |> ignore

                    let nested =
                        { reference "overlap" with
                            path = Path.Combine(dirty.path, "nested")
                        }

                    Expect.isError (store.ReserveWorktree(nested, DateTimeOffset.UtcNow)) "overlapping writable path"
                    File.WriteAllText(Path.Combine(dirty.path, "keep"), "before restart")

                use store = Store.Open directory
                let! notices = WorktreeHost.reconcileStartup data store CancellationToken.None
                Expect.isSome (store.GetWorktree dirty.id) "dirty reservation remains"

                Expect.equal
                    (File.ReadAllText(Path.Combine(dirty.path, "keep")))
                    "before restart"
                    "dirty content retained"

                Expect.isTrue
                    (notices |> List.exists (fun msg -> msg.Contains dirty.path))
                    "startup identifies retained path"

                Expect.isNone (store.GetWorktree empty.id) "empty reservation reclaimed"
                Expect.isFalse (Directory.Exists empty.path) "empty directory removed"

                let! result =
                    WorktreeHost.acquireWorktree data store store.ReserveWorktree root CancellationToken.None

                Expect.isError result "non-Git directory"
            })

let private backupPublication =
    testCase "maintenance publishes the database and Session files together and retries into the same destination"
    <| fun () ->
        withDirectorySync "backup-publication-" (fun root ->
            let source = Path.Combine(root, "source")
            let sourceStore = Config.storeDirectory source
            let archive = Path.Combine(root, "archive")
            let target = Path.Combine(root, "target")
            let targetStore = Config.storeDirectory target

            do
                use _store = Store.Open sourceStore
                Expect.isError (Maintenance.restore target sourceStore) "restore refuses an active source"
                Expect.isFalse (Directory.Exists target) "a source lock refusal leaves the target untouched"

            let sessions = Path.Combine(sourceStore, "sessions")
            File.WriteAllText(Path.Combine(sessions, "note"), "retained")
            let obstruction = Path.Combine(archive, "sessions")

            let publish staged =
                Expect.isTrue (File.Exists(Path.Combine(staged, "galatea.sqlite"))) "the database was staged"
                Expect.isTrue (File.Exists(Path.Combine(staged, "sessions", "note"))) "Session files were staged"
                Directory.CreateDirectory archive |> ignore
                File.WriteAllText(obstruction, "occupied")
                Directory.Move(staged, archive)
                Ok()

            Expect.throwsT<IOException>
                (fun () ->
                    Maintenance.copyStore (Backup.stage StoreCopy.Snapshot) sourceStore root publish
                    |> ignore)
                "an archive occupied during staging prevents publication"

            Expect.equal (Directory.GetFileSystemEntries archive) [| obstruction |] "no partial archive was published"
            Expect.isError (Maintenance.restore target archive) "unpublished backup cannot be restored"
            Expect.isEmpty (Directory.GetDirectories(root, ".galatea-copy-*")) "the failed stage was removed"

            File.Delete obstruction
            Maintenance.backup source archive |> ok

            Directory.CreateDirectory targetStore |> ignore
            let lockPath = Path.Combine(targetStore, "store.lock")
            let victim = Path.Combine(root, "victim")

            for exists in [ false; true ] do
                if exists then
                    File.WriteAllText(victim, "unchanged")

                File.CreateSymbolicLink(lockPath, victim) |> ignore
                Expect.isError (Maintenance.restore target archive) "a linked target lock blocks publication"
                Expect.equal (FileInfo(lockPath).LinkTarget) victim "the existing link survives"
                Expect.equal (File.Exists victim) exists "the link target was not created"
                File.Delete lockPath

            Expect.equal (File.ReadAllText victim) "unchanged" "the external file survives"

            let existing = Path.Combine(targetStore, "user-file")
            File.WriteAllText(existing, "keep")
            Expect.isError (Maintenance.restore target archive) "restore refuses occupied targets"
            Expect.equal (File.ReadAllText existing) "keep" "existing contents survive"
            Expect.isFalse (File.Exists lockPath) "refusal does not create a store lock"
            File.Delete existing
            let fileTarget = Path.Combine(root, "file-target")
            Directory.CreateDirectory fileTarget |> ignore
            File.WriteAllText(Config.storeDirectory fileTarget, "keep")
            Expect.isError (Maintenance.restore fileTarget archive) "restore refuses a file at the store path"
            Expect.equal (File.ReadAllText(Config.storeDirectory fileTarget)) "keep" "the file survives"

            for destination in [ target; Path.Combine(root, "fresh") ] do
                Maintenance.restore destination archive |> ok
                let restored = Config.storeDirectory destination
                Store.Validate restored

                Expect.equal
                    (File.ReadAllText(Path.Combine(restored, "sessions", "note")))
                    "retained"
                    "the archive publishes both parts")

let private restored =
    testCaseTask "restoring into another data directory seals foreign Active and Creating worktrees"
    <| fun () ->
        withDirectory "worktree-restore-" (fun root ->
            task {
                let data = Path.Combine(root, "A")
                let other = Path.Combine(root, "B")
                let trees = WorktreeHost.root data |> ok

                let refs =
                    [
                        for id in [ "active"; "creating" ] ->
                            {
                                id = id
                                path = Path.Combine(trees, id)
                                repoRoot = root
                                baseCommit = "base"
                            }
                    ]

                do
                    use store = Store.Open(Config.storeDirectory data)

                    for wt in refs do
                        Directory.CreateDirectory wt.path |> ignore
                        store.ReserveWorktree(wt, DateTimeOffset.UtcNow) |> ok

                    store.ActivateWorktree(refs.Head.id, DateTimeOffset.UtcNow) |> ok

                    let settings =
                        {
                            providerProfile = None
                            model = "test"
                            effort = None
                            instructions = None
                            profile = None
                            rawPrompt = false
                            workspace = Workspace.Worktree(refs.Head, WorkspaceAccess.ReadWrite)
                            extraDirs = []
                            tools = Set.empty
                            mode = PermissionMode.Default
                            escalation = EscalationPolicy.Ask
                        }

                    store.CreateSession(
                        settings,
                        SessionLineage.Root None,
                        None,
                        DateTimeOffset.UtcNow,
                        id = SessionId "owner"
                    )
                    |> ok
                    |> ignore

                let archive = Path.Combine(root, "backup")
                Maintenance.backup data archive |> ok
                Maintenance.restore other archive |> ok
                use restored = Store.Open(Config.storeDirectory other)
                let! notices = WorktreeHost.reconcileStartup other restored CancellationToken.None

                let admission =
                    HostWorktrees(
                        restored,
                        HostConfig.defaults restored (fun _ -> failtest "no model") [],
                        SessionCoordinator(ignore)
                    )

                for wt in refs do
                    Expect.equal (restored.GetWorktree wt.id).Value.state WorktreeState.Sealed "foreign tree sealed"
                    Expect.isFalse (admission.CanWrite wt) "cannot write original checkout"

                    Expect.isTrue
                        (notices
                         |> List.exists (fun text -> text.Contains wt.path && text.Contains "Sealed"))
                        "explains sealed path"

                let config =
                    { HostConfig.defaults restored (fun _ -> failtest "no model") [] with
                        worktrees.reclaim = WorktreeHost.reclaimWorktree other
                    }

                use host = Host.Start(restored, config)
                let! deleted = host.Delete(SessionId "owner", true)
                Expect.isOk deleted "restored owner deleted"
                Expect.isNone (restored.Session(SessionId "owner")) "Session deleted"
                Expect.isNone (restored.GetWorktree refs.Head.id) "foreign registration removed"
                Expect.isTrue (Directory.Exists refs.Head.path) "original checkout untouched"
                use original = Store.Open(Config.storeDirectory data)

                Expect.equal
                    (original.GetWorktree refs.Head.id).Value.state
                    WorktreeState.Active
                    "original owner retained"
            })

let private siblingWorktrees =
    testCaseTask "deleting sibling worktree Sessions reclaims both Git checkouts with custom filters disabled"
    <| fun () ->
        withTeam (fun _ _ -> []) (fun data repo root store service _ _ ->
            task {
                File.WriteAllText(Path.Combine(repo, ".git", "info", "attributes"), "baseline filter=uppercase")
                Galatea.GitFixture.run repo [ "config"; "filter.uppercase.smudge"; "tr a-z A-Z" ]
                Galatea.GitFixture.run repo [ "config"; "filter.uppercase.required"; "true" ]

                let child (parent: Session) source =
                    task {
                        let! acquired =
                            WorktreeHost.acquireWorktree data store store.ReserveWorktree source CancellationToken.None

                        let wt = ok acquired

                        Expect.equal
                            (File.ReadAllText(Path.Combine(wt.path, "baseline")))
                            "shared"
                            "checkout bypasses the transforming smudge filter"

                        let origin =
                            store.Append(parent.id, MessageBody.Notice "delegate", DateTimeOffset.UtcNow).message.id

                        let session =
                            store.CreateSession(
                                { parent.settings with
                                    workspace = Workspace.Worktree(wt, WorkspaceAccess.ReadWrite)
                                },
                                SessionLineage.Child(parent.id, origin),
                                None,
                                DateTimeOffset.UtcNow
                            )
                            |> ok

                        return session, wt
                    }

                let! _, first = child root repo
                let! _, second = child root first.path
                Expect.equal first.repoRoot second.repoRoot "both worktrees have one stable administrative root"
                // Exercise the parent-first ordering, including retry after Git already removed the checkout.
                let unrelated = repo + "-unmounted"
                Galatea.GitFixture.run repo [ "worktree"; "add"; "--detach"; unrelated; "HEAD" ]

                let pointer =
                    File.ReadAllText(Path.Combine(unrelated, ".git")).Trim().Substring("gitdir: ".Length)

                Directory.Move(unrelated, unrelated + "-offline")
                let! removed = WorktreeHost.reclaimWorktree data first CancellationToken.None
                ok removed
                Expect.isTrue (Directory.Exists pointer) "normal removal preserves the unrelated admin entry"
                Directory.Move(second.path, second.path + "-offline")
                let! deleted = service.Host.Delete(root.id, true)
                Expect.isOk deleted "subtree deletion completed"

                for wt in [ first; second ] do
                    Expect.isNone (store.GetWorktree wt.id) "removed registration"
                    Expect.isFalse (Directory.Exists wt.path) "removed checkout"

                Expect.equal
                    (Directory.GetDirectories(Path.Combine(first.repoRoot, "worktrees"))
                     |> Array.toList)
                    [ pointer ]
                    "only the unrelated unavailable checkout remains registered"
            })

let private peerFiles =
    testCaseTask "same-repo peer files are readable across the Group and writable only by their owner"
    <| fun () ->
        let mutable file = ""
        let mutable privateTree = ""
        let mutable writerId = ""
        let timelines = ConcurrentQueue<string>()

        let respond _ (req: ModelRequest) =
            match (List.last req.messages).body with
            | MessageBody.Input(Source.Peer _, [ Part.Text timeline ]) when
                timeline.EndsWith("edit peer", StringComparison.Ordinal)
                ->
                let path = file.Replace("'", "'\"'\"'", StringComparison.Ordinal)
                [ shell "edit-peer" $"test -r '{path}' && ! (printf changed > '{path}')" ]
            | MessageBody.Input(Source.Peer _, [ Part.Text timeline ]) when
                timeline.EndsWith("mount foreign", StringComparison.Ordinal)
                ->
                timelines.Enqueue timeline

                [
                    call
                        "mount-foreign"
                        "agent_spawn"
                        (TestJson.objectValue
                            [
                                "prompt", box ("inspect")
                                "workspace", box ("readonly_worktree")
                                "worktree_id", box (writerId)
                            ])
                ]
            | MessageBody.Input(Source.Peer _, [ Part.Text timeline ]) when
                timeline.EndsWith("shell peer", StringComparison.Ordinal)
                ->
                [
                    call
                        "shell-peer"
                        "shell"
                        (TestJson.objectValue
                            [
                                "command",
                                box (
                                    $"test -r '%s{file}' && test ! -w '%s{file}' && test ! -e '%s{privateTree}/baseline'"
                                )
                                "network", box (true)
                            ])
                ]
            | MessageBody.Input(Source.Peer _, _) ->
                [ call "read-peer" "read" (TestJson.objectValue [ "path", box (file) ]) ]
            | _ -> []

        withTeam respond (fun data repo root store service _ _ ->
            task {
                let host = service.Host

                let! first =
                    service.Host.AcquireWorktree (SessionId "writer") repo CancellationToken.None

                let! second =
                    service.Host.AcquireWorktree (SessionId "review-source") repo CancellationToken.None

                let writerTree, reviewTree = ok first, ok second
                file <- Path.Combine(writerTree.path, "candidate")
                File.WriteAllText(file, "shared")
                privateTree <- reviewTree.path
                writerId <- writerTree.id

                let create workspace mode =
                    host.CreateSession(
                        store,
                        { root.settings with
                            workspace = workspace
                            mode = mode
                        }
                    )
                    |> ok

                let writer =
                    create (Workspace.Worktree(writerTree, WorkspaceAccess.ReadWrite)) PermissionMode.Default

                let source =
                    create (Workspace.Worktree(reviewTree, WorkspaceAccess.ReadWrite)) PermissionMode.Default

                let blind =
                    create (Workspace.Worktree(reviewTree, WorkspaceAccess.ReadOnly)) PermissionMode.Bypass

                let chat = create Workspace.None PermissionMode.Bypass

                let peerDirectory =
                    Directory.CreateDirectory(Path.Combine(repo, "peer-directory")).FullName

                let peer =
                    create (Workspace.Dir(peerDirectory, WorkspaceAccess.ReadWrite)) PermissionMode.Default

                let other =
                    create
                        (Workspace.Dir(Directory.CreateDirectory(repo + "-foreign").FullName, WorkspaceAccess.ReadOnly))
                        PermissionMode.Default

                Galatea.GitFixture.run other.settings.directory.Value [ "init"; "-q" ]

                let roster =
                    [
                        "writer", writer
                        "peer", peer
                        "blind", blind
                        "chat", chat
                        "other", other
                        "root", root
                    ]

                let gid = GroupId "files"

                host.CreateGroup(
                    gid,
                    "Files",
                    roster
                    |> List.map (fun (name, s) ->
                        Galatea.Agent.GroupMemberEdit.Add(GroupMemberSession.Existing s.id, name, false))
                )
                |> ok
                |> ignore

                let wake name text =
                    host.PostGroupMessage(gid, text, Galatea.Agent.GroupDispatch.Handles [ name ])
                    |> ok
                    |> ignore

                let finish () =
                    eventually 8. "Group turns settle" (fun () -> not (host.Busy()))

                let outcome (s: Session) id =
                    (store.Tasks s.id |> List.find (fun t -> t.callId = id)).state

                let readPeer () =
                    task {
                        wake "peer" "read peer"
                        do! finish ()

                        match outcome peer "read-peer" with
                        | TaskState.Done(Outcome.Returned _) -> ()
                        | other -> failtestf "Expected peer read without approval, got %O" other
                    }

                Expect.equal
                    (BackendProjection.groupWorkspace blind.settings.workspace)
                    GroupWorkspace.DirRo
                    "borrowed workspace projects as read-only"

                Expect.equal
                    (GroupPresets.request
                        (Config.ModelBindings().Read)
                        data
                        store
                        (GroupPresetRequest.SaveGroup(ProfileName.create "borrowed", "files")))
                    (Error "Borrowed read-only worktree members cannot be saved in a Group preset.")
                    "cannot promote a reviewer in a preset"

                wake "other" "mount foreign"
                do! finish ()
                Expect.isFalse ((Seq.exactlyOne timelines).Contains writerId) "roster omits cross-repo worktree IDs"
                Expect.isEmpty (store.DirectChildren other.id) "cross-repo worktree was not mounted"

                match outcome other "mount-foreign" with
                | TaskState.Done(Outcome.Failed reason) -> Expect.stringContains reason "worktree" "mount refused"
                | other -> failtestf "Expected mount refusal, got %O" other

                do! readPeer ()
                wake "root" "shell peer"
                do! finish ()

                let shellTask =
                    store.Tasks root.id |> List.find (fun row -> row.callId = "shell-peer")

                Expect.equal
                    shellTask.facts
                    (Some(TaskFacts.Shell(Some 0, false)))
                    ($"OS shell reads only the authorized peer: {shellTask.state}")

                host.Close writer.id
                let! sealedTree = host.AwaitClosedWorktree writer.id

                Expect.equal
                    (ok sealedTree |> Option.get).state
                    WorktreeState.Sealed
                    "changed candidate retained for review"

                do! readPeer ()

                for name, s in [ "blind", blind; "chat", chat ] do
                    wake name "read peer"
                    do! finish ()

                    match outcome s "read-peer" with
                    | TaskState.Done(Outcome.Denied _) -> ()
                    | other -> failtestf "Expected %s to refuse read, got %O" name other

                wake "root" "edit peer"
                do! finish ()

                match outcome root "edit-peer" with
                | TaskState.Done(Outcome.Returned _) ->
                    let probe = store.Tasks root.id |> List.find (fun task -> task.callId = "edit-peer")

                    Expect.equal
                        probe.facts
                        (Some(TaskFacts.Shell(Some 0, false)))
                        "peer checkout is readable and rejects writes"
                | other -> failtestf "Expected the sandbox probe to run: %O" other

                Expect.equal (File.ReadAllText file) "shared" "owner bytes preserved"
                wake "other" "read peer"

                do!
                    eventually 8. "cross-repo read requires permission" (fun () ->
                        store.Tasks other.id
                        |> List.exists (fun t ->
                            match t.state with
                            | (TaskState.Active(ActiveTaskState.WaitingForPermission _)) -> true
                            | _ -> false))

                let approval = store.Tasks other.id |> List.find (fun t -> t.callId = "read-peer")
                host.Answer(approval.id, false) |> ok
                do! finish ()
                Galatea.GitFixture.run peerDirectory [ "init"; "-q" ]
                wake "peer" "read peer"

                let pendingPeerRead () =
                    store.Tasks peer.id
                    |> List.tryFind (fun t ->
                        match t.state with
                        | (TaskState.Active(ActiveTaskState.WaitingForPermission _)) -> t.callId = "read-peer"
                        | _ -> false)

                do!
                    eventually 8. "initializing a nested repository revokes inherited peer read authority" (fun () ->
                        pendingPeerRead () |> Option.isSome)

                host.Answer((pendingPeerRead () |> Option.get).id, false) |> ok
                do! finish ()
                host.Close source.id
            })

let private removedRosterTool =
    testCaseTask "a coordinator cannot call the removed roster tool"
    <| fun () ->
        let respond _ (req: ModelRequest) =
            match (List.last req.messages).body with
            | MessageBody.Input(Source.Peer _, _) ->
                [
                    call
                        "duplicate"
                        "group_manage"
                        (JsonElement.Parse
                            """{"action":"add","handle":"lead","workspace":"worktree","instructions":"write"}""")
                ]
            | _ -> []

        withTeam respond (fun _ _ root store service _ _ ->
            task {
                let group = GroupId "duplicate"

                service.Host.CreateGroup(
                    group,
                    "Duplicate",
                    [
                        Galatea.Agent.GroupMemberEdit.Add(GroupMemberSession.Existing root.id, "lead", true)
                    ]
                )
                |> ok
                |> ignore

                service.Host.PostGroupMessage(group, "add", Galatea.Agent.GroupDispatch.Coordinator)
                |> ok
                |> ignore

                do! eventually 8. "coordinator finished" (fun () -> not (service.Host.Busy()))
                let row = store.Tasks root.id |> List.exactlyOne

                match row.state with
                | TaskState.Done(Outcome.Denied reason) ->
                    Expect.stringContains reason "not available" "unknown tool denied"
                | other -> failtestf "Unexpected duplicate result %O" other

                Expect.isEmpty (store.ListWorktrees()) "no unclaimed registration"

                Expect.isEmpty (store.DirectChildren root.id) "no helper created"
            })

let private spawnRollback =
    testCaseTask "a failed private spawn discards its acquired Git checkout and registration"
    <| fun () ->
        let respond _ req =
            match prompt req with
            | Some "delegate" ->
                [
                    call
                        "spawn"
                        "agent_spawn"
                        (TestJson.objectValue [ "prompt", box ("write"); "workspace", box ("worktree") ])
                ]
            | _ -> []

        withTeam respond (fun data _ root store _ send _ ->
            task {
                store.WriteTransaction(fun tx ->
                    StoreSql.execute
                        tx
                        """CREATE TRIGGER refuse_child BEFORE INSERT ON sessions
                           WHEN NEW.parent_id IS NOT NULL AND EXISTS
                               (SELECT 1 FROM worktrees WHERE state='active' AND owner_session_id IS NULL)
                           BEGIN SELECT RAISE(ABORT, 'refused child after checkout'); END"""
                        []
                    |> ignore

                    Ok())
                |> ok

                do! send root.id "delegate"

                match (store.Tasks root.id |> List.exactlyOne).state with
                | TaskState.Done(Outcome.Failed reason) ->
                    Expect.stringContains reason "refused child after checkout" "fault reached after acquisition"
                | other -> failtestf "Expected child insertion failure, got %O" other

                Expect.isEmpty (store.DirectChildren root.id) "child creation rolled back"
                Expect.isEmpty (store.ListWorktrees()) "unclaimed registration removed"
                Expect.isEmpty (Directory.EnumerateFileSystemEntries(WorktreeHost.root data |> ok)) "checkout removed"
            })

let private damagedPeer =
    testCaseTask "a damaged peer checkout leaves healthy reads available and refuses its own borrower"
    <| fun () ->
        let mutable healthyFile = ""
        let mutable borrowedFile = ""

        let respond _ (request: ModelRequest) =
            let read path =
                [ call "inspect" "read" (TestJson.objectValue [ "path", box path ]) ]

            match (List.last request.messages).body with
            | MessageBody.Input(Source.Peer _, [ Part.Text text ]) when
                text.EndsWith("read healthy peer", StringComparison.Ordinal)
                ->
                read healthyFile
            | MessageBody.Input(Source.User, [ Part.Text "read replaced mount" ]) -> read borrowedFile
            | _ -> []

        withTeam respond (fun _ repo root store service send _ ->
            task {
                let token = CancellationToken.None
                let! first = service.Host.AcquireWorktree root.id repo token
                let! second = service.Host.AcquireWorktree root.id repo token
                let healthy, damaged = ok first, ok second
                healthyFile <- Path.Combine(healthy.path, "baseline")
                borrowedFile <- Path.Combine(damaged.path, "baseline")

                let create workspace =
                    service.Host.CreateSession(
                        service.Store,
                        { root.settings with
                            workspace = workspace
                        }
                    )
                    |> ok

                let healthyOwner = create (Workspace.Worktree(healthy, WorkspaceAccess.ReadWrite))
                let damagedOwner = create (Workspace.Worktree(damaged, WorkspaceAccess.ReadWrite))
                let borrower = create (Workspace.Worktree(damaged, WorkspaceAccess.ReadOnly))
                let group = GroupId "damaged-peer"

                service.Host.CreateGroup(
                    group,
                    "Peers",
                    [ "reader", root.id; "healthy", healthyOwner.id; "damaged", damagedOwner.id ]
                    |> List.map (fun (handle, id) ->
                        Galatea.Agent.GroupMemberEdit.Add(GroupMemberSession.Existing id, handle, false))
                )
                |> ok
                |> ignore

                let parked = damaged.path + "-parked"
                Directory.Move(damaged.path, parked)

                try
                    Directory.CreateSymbolicLink(damaged.path, healthy.path) |> ignore

                    service.Host.PostGroupMessage(
                        group,
                        "read healthy peer",
                        Galatea.Agent.GroupDispatch.Handles [ "reader" ]
                    )
                    |> ok
                    |> ignore

                    do! eventually 8. "the Group read finishes" (fun () -> not (service.Host.Busy()))

                    let state id =
                        (store.Tasks id |> List.find (fun row -> row.callId = "inspect")).state

                    match state root.id with
                    | TaskState.Done(Outcome.Returned parts) ->
                        Expect.stringContains (Part.text parts) "shared" "the healthy worktree is readable"
                    | other -> failtestf "Healthy peer read failed: %O" other

                    do! send borrower.id "read replaced mount"

                    match state borrower.id with
                    | TaskState.Done(Outcome.Denied reason) ->
                        Expect.stringContains
                            reason
                            "Invalid managed worktree location"
                            "the original mount fails closed"
                    | other -> failtestf "Expected the borrowed read to be denied, got %O" other
                finally
                    File.Delete damaged.path
                    Directory.Move(parked, damaged.path)
            })

let private groupRollback =
    testCaseTask "a failed second worktree acquisition reclaims the first checkout and registration"
    <| fun () ->
        withTeam (fun _ _ -> []) (fun data repo _ store service _ _ ->
            task {
                let spec name path =
                    GroupMemberSpec.InlineAgent
                        {
                            handle = name
                            is_coordinator = false
                            workspace = InlineWorkspace.Worktree(AbsolutePath.create path)
                            role_prompt = Some "review"
                            profile = None
                            provider = None
                            model = None
                            reasoning_effort = Galatea.Protocol.Change.Keep
                        }

                let outsideRepo = Path.GetDirectoryName repo |> nonNull

                let command =
                    GroupRequest.Create("rollback", [ spec "first" repo; spec "second" outsideRepo ])

                let! reply =
                    AgentRequests.handle service (Request.Group("create", command)) CancellationToken.None

                Expect.isError reply "a non-Git source refuses the second acquisition"
                Expect.isEmpty (store.ListWorktrees()) "no unclaimed registration"
                Expect.isEmpty (store.ListGroups()) "no partially created group"
                let trees = WorktreeHost.root data |> ok
                Expect.isEmpty (Directory.EnumerateFileSystemEntries trees) "first checkout removed"
            })

let private pruneMatrix =
    testCaseTask "real Git sealing, listing and pruning distinguish changes, reachability, ownership and borrowers"
    <| fun () ->
        withTeam (fun _ _ -> []) (fun data repo root store service _ request ->
            task {
                let ct = CancellationToken.None
                let now () = DateTimeOffset.UtcNow

                let acquire () =
                    task {
                        let! wt = WorktreeHost.acquireWorktree data store store.ReserveWorktree repo ct
                        return ok wt
                    }

                let capture (wt: WorktreeRef) =
                    task {
                        let! result = WorktreeHost.sealWorktree data wt ct
                        return ok result
                    }

                let setSealed (wt: WorktreeRef) =
                    task {
                        let! seal = capture wt
                        store.SealWorktree(wt.id, seal.diffSummary, now ()) |> ok
                        return seal
                    }

                let! clean = acquire ()
                let! untouched = setSealed clean
                Expect.equal untouched { clean = true; diffSummary = None } "no changes"
                let! dirty = acquire ()
                File.WriteAllText(Path.Combine(dirty.path, "baseline"), "modified")
                let! tracked = capture dirty
                Expect.isFalse tracked.clean "modified tracked file"
                Expect.stringContains tracked.diffSummary.Value "baseline" "tracked summary"
                File.WriteAllText(Path.Combine(dirty.path, "baseline"), "shared")
                File.WriteAllText(Path.Combine(dirty.path, "untracked"), "new")
                let! untracked = setSealed dirty
                Expect.isFalse untracked.clean "untracked file"
                Expect.stringContains untracked.diffSummary.Value "untracked" "untracked summary"

                let commit label =
                    task {
                        let! wt = acquire ()

                        Galatea.GitFixture.run
                            wt.path
                            [
                                "-c"
                                "user.name=Fixture"
                                "-c"
                                "user.email=test@example.invalid"
                                "commit"
                                "--allow-empty"
                                "-qm"
                                label
                            ]

                        let! seal = setSealed wt
                        Expect.isFalse seal.clean "a new commit with an identical tree is retained"
                        Expect.stringContains seal.diffSummary.Value "HEAD " "empty commit has a summary"
                        return wt
                    }

                let! ignored = acquire ()
                File.AppendAllText(Path.Combine(ignored.repoRoot, "info", "exclude"), "\nignored-cache\n")
                File.WriteAllText(Path.Combine(ignored.path, "ignored-cache"), "local data")

                let writer =
                    service.Host.CreateSession(
                        service.Store,
                        { root.settings with
                            workspace = Workspace.Worktree(ignored, WorkspaceAccess.ReadWrite)
                        }
                    )
                    |> ok

                service.Host.Close writer.id
                let! idle = service.Host.WhenIdle(TimeSpan.FromSeconds 10.)
                Expect.isTrue idle "close settled"
                let preserved = (store.GetWorktree ignored.id).Value
                Expect.equal preserved.state WorktreeState.Sealed "ignored file prevents auto reclaim"
                Expect.stringContains preserved.diffSummary.Value "ignored-cache" "summary explains preservation"

                let! detached = commit "offline detached"
                Directory.Move(detached.path, detached.path + "-offline")
                let! unmerged = commit "detached"
                let! merged = commit "reachable"
                Galatea.GitFixture.run merged.path [ "branch"; "accepted" ]
                let! missing = acquire ()
                Directory.Move(missing.path, missing.path + "-offline")
                let! gone = setSealed missing
                Expect.equal gone { clean = false; diffSummary = None } "missing checkout requires explicit cleanup"
                let! borrowed = acquire ()

                let borrower =
                    store.CreateSession(
                        { root.settings with
                            workspace = Workspace.Worktree(borrowed, WorkspaceAccess.ReadOnly)
                        },
                        SessionLineage.Root None,
                        None,
                        now ()
                    )
                    |> ok

                let! _ = setSealed borrowed

                let! refused =
                    service.WorktreeRequest(WorktreeRequest.Reclaim(WorktreeId.create borrowed.id), ct)

                Expect.isError refused "open borrower"

                let foreign =
                    { clean with
                        id = "foreign"
                        path = repo
                    }

                store.RegisterWorktree(foreign, None, now ()) |> ok
                store.SealWorktree(foreign.id, None, now ()) |> ok
                let! listed = request (Request.Worktree("list", WorktreeRequest.List None))

                match listed with
                | ServerFrame.Reply(_, HostReply.Worktree(WorktreeReply.Listed(rows, None))) ->
                    Expect.equal rows (rows |> List.sortBy (fun row -> -row.updated_at, row.id)) "stable list order"

                    for id, status, ahead, borrowers in
                        [
                            clean.id, WorktreeStatus.Clean, Some 0, 0
                            dirty.id, WorktreeStatus.Dirty, Some 0, 0
                            unmerged.id, WorktreeStatus.Unmerged, Some 1, 0
                            merged.id, WorktreeStatus.Merged, Some 1, 0
                            missing.id, WorktreeStatus.Missing, Some 0, 0
                            detached.id, WorktreeStatus.Unmerged, Some 1, 0
                            ignored.id, WorktreeStatus.Dirty, Some 0, 0
                            borrowed.id, WorktreeStatus.Clean, Some 0, 1
                            foreign.id, WorktreeStatus.Foreign, None, 1
                        ] do
                        let row = rows |> List.find (fun row -> row.id = id)
                        Expect.equal (row.status, row.ahead_commits, row.borrowers) (status, ahead, borrowers) id
                | other -> failtestf "unexpected reply %O" other

                let prune all reclaimed skipped =
                    task {
                        let! reply = request (Request.Worktree("prune", WorktreeRequest.Prune all))

                        match reply with
                        | ServerFrame.Reply(_, HostReply.Worktree(WorktreeReply.Pruned(removed, kept, []))) ->
                            Expect.equal
                                (Set.ofList removed, Set.ofList kept)
                                (Set.ofList reclaimed, Set.ofList skipped)
                                "prune selection"
                        | other -> failtestf "unexpected reply %O" other
                    }

                do!
                    prune
                        false
                        [ clean.id; merged.id; missing.id ]
                        [ dirty.id; unmerged.id; detached.id; ignored.id; borrowed.id; foreign.id ]

                do! prune true [ dirty.id; unmerged.id; detached.id; ignored.id ] [ borrowed.id; foreign.id ]

                for wt in [ clean; merged; missing; dirty; unmerged ] do
                    Expect.equal (store.GetWorktree wt.id).Value.state WorktreeState.Reclaimed "historical row"
                    Expect.isFalse (Directory.Exists wt.path) "checkout removed"

                Expect.isTrue (Directory.Exists borrowed.path) "borrowed checkout retained"
                service.Host.Close borrower.id
                do! prune false [ borrowed.id ] [ foreign.id ]
                service.Host.Close root.id

                let! _ =
                    request (Request.Worktree("explicit", WorktreeRequest.Reclaim(WorktreeId.create foreign.id)))

                Expect.isTrue (File.Exists(Path.Combine(repo, "baseline"))) "foreign checkout untouched"
                let! notices = WorktreeHost.reconcileStartup data store CancellationToken.None
                Expect.isEmpty notices "reclaimed rows produce no startup notices"
            })

let private childReasoningEffort =
    testCaseTask "spawn can inherit or clear profile effort and bind_model can clear an idle child"
    <| fun () ->
        let mutable childId = ""
        let clear = TestJson.element (None: string option)

        let respond _ req =
            match prompt req with
            | Some "spawn" ->
                [
                    call
                        "inherit"
                        "agent_spawn"
                        (JsonElement.Parse """{"prompt":"work","profile":"reviewer","auto_close":false}""")
                    call
                        "clear"
                        "agent_spawn"
                        (TestJson.objectValue
                            [
                                "prompt", box ("work")
                                "profile", box ("reviewer")
                                "reasoning_effort", box (clear)
                            ])
                ]
            | Some "clear binding" ->
                [
                    call
                        "bind"
                        "agent_manage"
                        (TestJson.objectValue
                            [
                                "action", box ("bind_model")
                                "session", box (childId)
                                "reasoning_effort", box (clear)
                            ])
                ]
            | _ -> []

        withTeam respond (fun data _ root store _ send _ ->
            task {
                let profiles = Directory.CreateDirectory(Path.Combine(data, "profiles"))

                File.WriteAllText(
                    Path.Combine(profiles.FullName, "reviewer.md"),
                    "---\nname: reviewer\nreasoning_effort: high\n---\nReview."
                )

                do! send root.id "spawn"

                let spawned callId =
                    let spawn = receipt store root.id callId
                    SessionId(nonNull (spawn.GetProperty("session_id").GetString()))

                let child = spawned "inherit"
                let before = (store.Session child).Value.settings
                Expect.equal before.effort (Some "high") "omission inherits the profile tier"

                Expect.isNone
                    (store.Session(spawned "clear")).Value.settings.effort
                    "explicit null overrides the profile"

                childId <- BackendProjection.sessionText child
                do! send root.id "clear binding"
                receipt store root.id "bind" |> ignore
                Expect.equal (store.Session child).Value.settings { before with effort = None } "only effort changes"
            })

let private unchangedChild =
    testCaseTask "closing a zero-change private child reclaims Git administration and preserves its history"
    <| fun () ->
        let mutable sid = ""

        let respond _ req =
            match prompt req with
            | Some "start" ->
                [
                    call
                        "start"
                        "agent_spawn"
                        (TestJson.objectValue [ "prompt", box ("inspect"); "workspace", box ("worktree") ])
                ]
            | Some "finish" ->
                [
                    call
                        "finish"
                        "agent_manage"
                        (TestJson.objectValue [ "session", box (sid); "action", box ("close") ])
                ]
            | _ -> []

        withTeam respond (fun _ _ root store _ send request ->
            task {
                do! send root.id "start"
                let spawn = receipt store root.id "start"
                sid <- nonNull (spawn.GetProperty("session_id").GetString())
                let id = nonNull (spawn.GetProperty("worktree_id").GetString())
                let wt = (store.GetWorktree id).Value

                let admin =
                    File.ReadAllText(Path.Combine(wt.path, ".git")).Trim().Substring("gitdir: ".Length)

                Expect.isTrue (Directory.Exists admin) "registered while open"
                let history = store.Path(SessionId sid)
                do! send root.id "finish"
                let result = receipt store root.id "finish"
                Expect.equal (result.GetProperty("worktree_state").GetString()) "reclaimed" "close receipt"

                Expect.isFalse
                    (Directory.Exists admin || Directory.Exists wt.path)
                    "checkout and git registration removed"

                Expect.isTrue (store.Session(SessionId sid)).Value.closed "closed Session retained"
                let saved = store.Path(SessionId sid)

                for message in history do
                    Expect.contains saved message "child history retained"

                let! _ =
                    request (Request.Control("fork", ControlRequest.Fork(sid, "retained-fork", None)))

                let fork =
                    (store.Session(SessionId(SessionTarget.ofSelector "retained-fork"))).Value

                Expect.equal fork.settings.workspace Workspace.None "retained conversation has no checkout"

                Expect.equal
                    (store.Path fork.id |> List.map _.body)
                    (saved |> List.map _.body)
                    "fork preserves history"

                let! reply = request (Request.Worktree("list", WorktreeRequest.List None))

                match reply with
                | ServerFrame.Reply(_, HostReply.Worktree(WorktreeReply.Listed([ row ], None))) ->
                    Expect.equal
                        (row.state, row.status, row.owner_session)
                        (WorktreeState.Reclaimed, WorktreeStatus.Reclaimed, Some sid)
                        "historical metadata"
                | other -> failtestf "unexpected listing %O" other
            })

let private reclaimBoundaries =
    testCaseTask "reclaim rechecks under reservation, refuses a replacement repository and reports Git failures"
    <| fun () ->
        withTeam (fun _ _ -> []) (fun data repo root store service _ request ->
            task {
                let ct = CancellationToken.None

                let acquire () =
                    task {
                        let! acquired = service.Host.AcquireWorktree root.id repo ct
                        return ok acquired
                    }

                let seal (wt: WorktreeRef) =
                    store.SealWorktree(wt.id, Some "reviewed", DateTimeOffset.UtcNow) |> ok

                let! wt = acquire ()
                seal wt

                let inspect (wt: WorktreeRef) =
                    WorktreeHost.inspectWorktree data (store.GetWorktree wt.id).Value ct

                let! initial = inspect wt
                Expect.equal (fst initial) WorktreeStatus.Clean "initial prune candidate"

                let verify row token =
                    task {
                        Expect.equal
                            (store.GetWorktree wt.id).Value.state
                            WorktreeState.ReclaimPending
                            "reservation held"

                        let! concurrent = service.Host.ReclaimWorktree(wt.id, ct)
                        Expect.equal concurrent (Error "The worktree is busy.") "exclusive check"
                        File.WriteAllText(Path.Combine(wt.path, "last-minute"), "preserve")

                        let borrower =
                            { root.settings with
                                workspace = Workspace.Dir(wt.path, WorkspaceAccess.ReadOnly)
                            }

                        Expect.isError
                            (service.Host.CreateSession(service.Store, borrower))
                            "directory borrower refused after reservation"

                        return! WorktreeHost.verifyPrunable data row token
                    }

                let! refused = service.Host.ReclaimWorktree(wt.id, ct, verify = verify)
                Expect.equal refused (Error "Worktree is no longer safe to prune.") "late change refuses removal"
                let restored = (store.GetWorktree wt.id).Value

                Expect.equal
                    (restored.state, restored.diffSummary)
                    (WorktreeState.Sealed, Some "reviewed")
                    "restored before deletion"

                Expect.isTrue (File.Exists(Path.Combine(wt.path, "last-minute"))) "checkout intact"
                store.BeginWorktreeReclaim(wt.id, DateTimeOffset.UtcNow) |> ok |> ignore

                let! pending =
                    service.Host.ReclaimWorktree(wt.id, ct, verify = WorktreeHost.verifyPrunable data)

                Expect.isError pending "unsafe retry rejected"

                Expect.equal
                    (store.GetWorktree wt.id).Value.state
                    WorktreeState.ReclaimPending
                    "previous removal remains pending"

                Directory.Move(wt.path, wt.path + "-original")
                Directory.CreateDirectory wt.path |> ignore
                Galatea.GitFixture.run wt.path [ "init"; "-q" ]
                let! status, _ = inspect wt
                Expect.equal status WorktreeStatus.Foreign "replacement repo"
                let! sealedTree = WorktreeHost.sealWorktree data wt ct
                let! removed = WorktreeHost.reclaimWorktree data wt ct
                let refusal = "Managed worktree belongs to a different Git repository."
                Expect.equal sealedTree (Error refusal) "foreign seal refused"
                Expect.equal removed (Error refusal) "foreign removal refused"
                Expect.isTrue (Directory.Exists(Path.Combine(wt.path, ".git"))) "foreign repository preserved"

                let! locked = acquire ()
                seal locked
                Galatea.GitFixture.run repo [ "worktree"; "lock"; locked.path ]
                let! pruned = request (Request.Worktree("prune", WorktreeRequest.Prune false))

                match pruned with
                | ServerFrame.Reply(_, HostReply.Worktree(WorktreeReply.Pruned([], skipped, [ failure ]))) ->
                    Expect.equal skipped [ wt.id ] "foreign skipped"
                    Expect.equal failure.worktree_id locked.id "Git failure retained"
                    Expect.stringContains failure.reason "locked" "physical failure reason"
                | other -> failtestf "unexpected prune result %O" other

                Directory.Move(locked.path, locked.path + "-missing")
                let! missing, _ = inspect locked
                Expect.equal missing WorktreeStatus.Dirty "missing locked administration preserved"
            })

let private startupAndMissing =
    testCaseTask "startup finishes interrupted seals and preserves changed unclaimed worktrees"
    <| fun () ->
        withTeam (fun _ _ -> []) (fun data repo root store service _ _ ->
            task {
                let ct = CancellationToken.None

                let acquire () =
                    task {
                        let! result = service.Host.AcquireWorktree root.id repo ct
                        return ok result
                    }

                let owner (wt: WorktreeRef) =
                    service.Host.CreateSession(
                        service.Store,
                        { root.settings with
                            workspace = Workspace.Worktree(wt, WorkspaceAccess.ReadWrite)
                        }
                    )
                    |> ok

                let! clean = acquire ()
                let! dirty = acquire ()
                let! incomplete = acquire ()
                let closed = owner incomplete
                store.CloseSessions([ closed.id ], DateTimeOffset.UtcNow) |> ignore

                for wt in [ dirty; incomplete ] do
                    File.WriteAllText(Path.Combine(wt.path, "keep"), "edited")

                let! notices = WorktreeHost.reconcileStartup data store CancellationToken.None

                Expect.contains
                    notices
                    ("Preserved unclaimed worktree for inspection: " + dirty.path)
                    "unclaimed changes exposed"

                Expect.equal
                    (store.GetWorktree clean.id).Value.state
                    WorktreeState.Reclaimed
                    "clean unclaimed checkout reclaimed"

                for wt in [ dirty; incomplete ] do
                    let row = (store.GetWorktree wt.id).Value
                    Expect.equal row.state WorktreeState.Sealed "manageable"
                    Expect.stringContains row.diffSummary.Value "keep" "captured diff"

                let creating =
                    { clean with
                        id = "creating"
                        path = Path.Combine(Path.GetDirectoryName(clean.path) |> nonNull, "creating")
                    }

                store.ReserveWorktree(creating, DateTimeOffset.UtcNow) |> ok
                let! reclaimed = service.Host.ReclaimWorktree(creating.id, ct)
                Expect.isOk reclaimed "ownerless Creating row reclaimable"

                let! missing = acquire ()
                let! substituted = acquire ()
                let pointer = Path.Combine(substituted.path, ".git")
                File.Move(pointer, pointer + ".saved")
                File.CreateSymbolicLink(pointer, pointer + ".saved") |> ignore
                Directory.Delete(missing.path, true)
                Directory.Delete(incomplete.path, true)
                Directory.Delete(repo, true)
                let! deleted = service.Host.Delete(closed.id, false)
                Expect.isOk deleted "delete when checkout and repository are gone"
                let! gone = service.Host.ReclaimWorktree(missing.id, ct)
                Expect.isOk gone "explicitly reclaim missing ownerless Active checkout"
                let! unsafe = service.Host.ReclaimWorktree(substituted.id, ct)

                Expect.equal
                    unsafe
                    (Error "Managed worktree belongs to a different Git repository.")
                    "orphan requires a direct pointer"

                Expect.isTrue (Directory.Exists substituted.path) "unverified orphan preserved"
                let! orphan = service.Host.ReclaimWorktree(dirty.id, ct)
                Expect.isOk orphan "orphaned checkout pointer verifies a deleted repository"
                Expect.isFalse (Directory.Exists dirty.path) "orphan removed"
            })

let private worktreePages =
    testCaseTask "worktree pages stay within the wire limit with large summaries and tied timestamps"
    <| fun () ->
        withTeam (fun _ _ -> []) (fun data repo _ store _ _ request ->
            task {
                let root = WorktreeHost.root data |> ok
                let now = DateTimeOffset.UtcNow
                let summary = String.replicate 5500 "猫"
                let ids = [ for n in 1..101 -> $"tree-%03d{n}" ]

                for id in List.rev ids do
                    let wt =
                        {
                            id = id
                            path = Path.Combine(root, id)
                            repoRoot = repo
                            baseCommit = "base"
                        }

                    store.RegisterWorktree(wt, None, now) |> ok
                    store.SealWorktree(id, Some summary, now) |> ok

                let rows = ResizeArray<string>()
                let mutable cursor = None

                for size in [ 50; 50; 1 ] do
                    let! page = request (Request.Worktree("page", WorktreeRequest.List cursor))

                    match page with
                    | ServerFrame.Reply(_, HostReply.Worktree(WorktreeReply.Listed(items, next))) ->
                        Expect.hasLength items size "default page size"

                        for row in items do
                            Expect.equal row.diff_summary (Some(String.replicate 170 "猫")) "UTF-8 boundary"
                            rows.Add row.id

                        cursor <- next
                        Expect.equal next.IsNone (size = 1) "cursor only while rows remain"
                    | other -> failtestf "unexpected page %O" other

                Expect.equal (List.ofSeq rows) ids "every row exactly once"
            })

let private controlledApply =
    testCaseTask "controlled apply preserves the sealed index and refuses unsafe targets and oversized patches"
    <| fun () ->
        withTeam (fun _ _ -> []) (fun data repo root store service _ request ->
            task {
                let ct = CancellationToken.None
                let managed = WorktreeHost.root data |> ok

                for number in 1..15 do
                    let id = $"reserved-%d{number}"

                    store.ReserveWorktree(
                        {
                            id = id
                            path = Path.Combine(managed, id)
                            repoRoot = repo
                            baseCommit = "base"
                        },
                        DateTimeOffset.UtcNow
                    )
                    |> ok

                let acquire () =
                    service.Host.AcquireWorktree root.id repo ct

                let! reservations = Task.WhenAll [| acquire (); acquire () |]
                let wt = reservations |> Array.choose Result.toOption |> Array.exactlyOne

                Expect.equal
                    (reservations |> Array.filter Result.isError |> Array.length)
                    1
                    "one reservation wins the shared limit"

                let apply dir reclaim =
                    service.WorktreeRequest(
                        WorktreeRequest.Apply(WorktreeId.create wt.id, AbsolutePath.create (dir), reclaim),
                        ct
                    )

                let! active = apply repo false
                Expect.isError active "only a sealed checkout may be applied"
                let source name = Path.Combine(wt.path, name)
                let target name = Path.Combine(repo, name)

                let commit dir =
                    Galatea.GitFixture.run
                        dir
                        [
                            "-c"
                            "user.name=Fixture"
                            "-c"
                            "user.email=fixture@example.invalid"
                            "commit"
                            "-qam"
                            "change"
                        ]

                let git args = Galatea.GitFixture.run wt.path args
                File.WriteAllText(source "committed", "child commit")
                git [ "add"; "committed" ]
                commit wt.path
                File.WriteAllText(source "baseline", "staged")
                git [ "add"; "baseline" ]
                File.WriteAllText(source "baseline", "final")
                let bytes = [| 0uy; 255uy; 13uy; 10uy; 254uy |]
                File.WriteAllBytes(source "binary", bytes)
                let admin = File.ReadAllText(source ".git").Trim().Substring("gitdir: ".Length)
                let index = Path.Combine(admin, "index")
                File.WriteAllText(source ".gitignore", "forced.bin\n")
                File.WriteAllBytes(source "forced.bin", bytes)
                git [ "add"; "-f"; "forced.bin" ]
                git [ "config"; "diff.context"; "0" ]
                git [ "config"; "diff.noprefix"; "true" ]
                git [ "config"; "diff.mnemonicPrefix"; "true" ]
                git [ "config"; "core.autocrlf"; "true" ]
                let original = File.ReadAllBytes index
                store.SealWorktree(wt.id, Some "changes", DateTimeOffset.UtcNow) |> ok
                let! another = acquire ()
                let empty = ok another

                let rejectManaged () =
                    task {
                        let! denied = apply empty.path true

                        Expect.equal
                            denied
                            (Error "Cannot apply a worktree into a host-managed worktree directory.")
                            "managed target refused"

                        Expect.isFalse (File.Exists(Path.Combine(empty.path, "forced.bin"))) "other checkout untouched"
                        Expect.isTrue (Directory.Exists wt.path) "source retained"
                    }

                do! rejectManaged ()
                store.SealWorktree(empty.id, None, DateTimeOffset.UtcNow) |> ok
                do! rejectManaged ()

                let! unchanged =
                    service.WorktreeRequest(
                        WorktreeRequest.Apply(WorktreeId.create empty.id, AbsolutePath.create (repo), false),
                        ct
                    )

                Expect.equal unchanged (Error "No non-ignored changes to apply.") "empty sealed checkout"

                let other = Directory.CreateDirectory(Path.Combine(data, "other")).FullName
                Galatea.GitFixture.run other [ "init"; "-q" ]
                let link = Path.Combine(data, "link")
                Directory.CreateSymbolicLink(link, repo) |> ignore

                for invalid in [ other; wt.path; link; Path.Combine(data, "absent") ] do
                    let! refused = apply invalid false
                    Expect.isError refused invalid

                File.WriteAllText(target "mine", "keep")
                let! dirty = apply repo false

                Expect.equal
                    dirty
                    (Error
                        "Target repository has uncommitted changes. Commit or stash them before applying a worktree.")
                    "dirty target"

                Expect.equal (File.ReadAllText(target "mine")) "keep" "untracked user file"
                File.Delete(target "mine")

                let large =
                    System.Security.Cryptography.RandomNumberGenerator.GetBytes(14 * 1024 * 1024)

                File.WriteAllBytes(source "oversized", large)
                let! oversized = apply repo false

                Expect.equal
                    oversized
                    (Error "Worktree patch exceeds the 16 MiB apply limit.")
                    "raw binary patch is bounded"

                File.Delete(source "oversized")
                Expect.equal (File.ReadAllText(target "baseline")) "shared" "no tracked edits"
                Expect.isFalse (File.Exists(target "committed") || File.Exists(target "binary")) "no new files"
                File.WriteAllText(target "baseline", "target commit")
                commit repo
                let! conflict = apply repo false

                match conflict with
                | Error reason ->
                    for detail in [ wt.baseCommit; wt.path; "target HEAD" ] do
                        Expect.stringContains reason detail "drift diagnostic"
                | Ok _ -> failtest "conflicting apply succeeded"

                Expect.equal (File.ReadAllText(target "baseline")) "target commit" "conflicting target preserved"
                Expect.isFalse (File.Exists(target "committed") || File.Exists(target "binary")) "no partial apply"

                File.WriteAllText(target "baseline", "shared")
                commit repo
                let! drift = apply repo false
                Expect.isError drift "identical bytes at a different target commit still require a fresh review"
                Galatea.GitFixture.run repo [ "switch"; "--detach"; wt.baseCommit ] |> ignore

                let! applied =
                    request (
                        Request.Worktree(
                            "apply",
                            WorktreeRequest.Apply(WorktreeId.create wt.id, AbsolutePath.create (repo), false)
                        )
                    )

                match applied with
                | ServerFrame.Reply(_, HostReply.Worktree(WorktreeReply.Applied(row, dir, stat))) ->
                    Expect.equal (dir, row.state) (repo, WorktreeState.Sealed) "checkout retained"

                    for name in [ "committed"; "baseline"; "binary" ] do
                        Expect.stringContains stat name "full stat"
                | other -> failtestf "unexpected apply reply %O" other

                Expect.equal (File.ReadAllText(target "baseline")) "final" "working copy overrides real staged content"
                Expect.equal (File.ReadAllText(target "committed")) "child commit" "beyond original base"
                Expect.equal (File.ReadAllBytes(target "binary")) bytes "raw binary file"
                Expect.equal (File.ReadAllBytes index) original "sealed real index is byte-identical"
                Expect.equal (File.ReadAllBytes(target "forced.bin")) bytes "force-added ignored content applied"
                Galatea.GitFixture.run repo [ "diff"; "--cached"; "--quiet" ]
            })

let private gitlinkApply =
    testCaseTask "gitlink changes refuse apply and reclaim without altering either checkout"
    <| fun () ->
        withTeam (fun _ _ -> []) (fun data repo _ store service _ _ ->
            task {
                let ct = CancellationToken.None
                let! acquired = WorktreeHost.acquireWorktree data store store.ReserveWorktree repo ct
                let wt = ok acquired
                let git = Galatea.GitFixture.run wt.path
                Directory.CreateDirectory(Path.Combine(wt.path, "module")) |> ignore

                git
                    [
                        "update-index"
                        "--add"
                        "--cacheinfo"
                        "160000," + wt.baseCommit + ",module"
                    ]

                File.WriteAllText(Path.Combine(wt.path, "baseline"), "child edit")
                store.SealWorktree(wt.id, Some "candidate", DateTimeOffset.UtcNow) |> ok

                for present in [ true; false ] do
                    if not present then
                        Directory.Delete(Path.Combine(wt.path, "module"))

                    let! applied =
                        service.WorktreeRequest(
                            WorktreeRequest.Apply(WorktreeId.create wt.id, AbsolutePath.create (repo), true),
                            ct
                        )

                    Expect.equal
                        applied
                        (Error(
                            "Worktree contains submodule commit changes that cannot be applied safely as a working-tree patch. Inspect or merge the sealed worktree manually at "
                            + wt.path
                            + "."
                        ))
                        "gitlink diagnostic"

                    Expect.equal (File.ReadAllText(Path.Combine(repo, "baseline"))) "shared" "target unchanged"
                    Expect.isFalse (Directory.Exists(Path.Combine(repo, "module"))) "no partial patch"

                    Expect.equal
                        (store.GetWorktree wt.id).Value.state
                        WorktreeState.Sealed
                        "manual merge remains available"

                    Expect.isTrue (Directory.Exists wt.path) "sealed checkout retained"
            })

let private ignoredApply =
    testCaseTask
        "apply with reclaim preserves a force-added ignored file and applies contextual hunks under local diff settings"
    <| fun () ->
        withTeam (fun _ _ -> []) (fun data repo _ store service _ _ ->
            task {
                let git = Galatea.GitFixture.run repo
                let original = "one\ntwo\nthree\nfour\nfive\nsix\nseven\n"
                let changed = original.Replace("four", "four changed")
                File.WriteAllText(Path.Combine(repo, "baseline"), original)
                File.WriteAllText(Path.Combine(repo, ".gitignore"), "forced.txt\n")
                git [ "add"; "--all" ]

                git
                    [
                        "-c"
                        "user.name=Fixture"
                        "-c"
                        "user.email=fixture@example.invalid"
                        "commit"
                        "-qm"
                        "multi-line baseline"
                    ]

                let ct = CancellationToken.None
                let! acquired = WorktreeHost.acquireWorktree data store store.ReserveWorktree repo ct
                let wt = ok acquired
                File.WriteAllText(Path.Combine(wt.path, "baseline"), changed)
                File.WriteAllText(Path.Combine(wt.path, "forced.txt"), "preserved")
                Galatea.GitFixture.run wt.path [ "add"; "-f"; "forced.txt" ]

                for key, value in
                    [
                        "diff.context", "0"
                        "diff.noprefix", "true"
                        "diff.mnemonicPrefix", "true"
                        "core.autocrlf", "true"
                    ] do
                    git [ "config"; key; value ]

                store.SealWorktree(wt.id, Some "changes", DateTimeOffset.UtcNow) |> ok

                let! applied =
                    service.WorktreeRequest(
                        WorktreeRequest.Apply(WorktreeId.create wt.id, AbsolutePath.create (repo), true),
                        ct
                    )

                Expect.isOk applied "apply followed by reclaim"
                Expect.equal (File.ReadAllText(Path.Combine(repo, "baseline"))) changed "interior hunk applied"

                Expect.equal
                    (File.ReadAllText(Path.Combine(repo, "forced.txt")))
                    "preserved"
                    "ignored file survives reclaim"

                Expect.equal (store.GetWorktree wt.id).Value.state WorktreeState.Reclaimed "reclaimed"
                Expect.isFalse (Directory.Exists wt.path) "source removed"
            })

let private applyCancellation =
    let wrapper realGit =
        $$"""#!/bin/sh
bin=${0%/*}
mode=
for arg do
    case "$arg" in
        rev-list) mode=inspect ;;
        apply) mode=write ;;
        --check) mode=check ;;
    esac
done
{{realGit}} "$@" || exit $?
if [ -n "$mode" ] && [ -f "$bin/gate-$mode" ]; then
    printf '%s\n' "$$" > "$bin/pid-$mode"
    touch "$bin/entered-$mode"
    while [ ! -f "$bin/release" ]; do sleep 0.02; done
fi
"""

    testSequenced (
        testCaseTask
            "cancellation during check leaves the target clean and cancellation after Git writes returns success"
        <| fun () ->
            withTeam (fun _ _ -> []) (fun data repo _ store service _ _ ->
                task {
                    let! acquired =
                        WorktreeHost.acquireWorktree data store store.ReserveWorktree repo CancellationToken.None

                    let wt = ok acquired
                    File.WriteAllText(Path.Combine(wt.path, "baseline"), "landed")
                    store.SealWorktree(wt.id, Some "changed", DateTimeOffset.UtcNow) |> ok
                    let prior = Environment.GetEnvironmentVariable("PATH") |> nonNull
                    let bin = Directory.CreateDirectory(Path.Combine(data, "git-test")).FullName

                    let shim = Path.Combine(bin, "git")
                    File.WriteAllText(shim, wrapper (Galatea.GitFixture.quotedGitPath prior))

                    File.SetUnixFileMode(
                        shim,
                        UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                    )

                    try
                        Environment.SetEnvironmentVariable("PATH", bin + string Path.PathSeparator + prior)

                        let inspectGate = Path.Combine(bin, "gate-inspect")
                        File.WriteAllText(inspectGate, "")
                        use inspectCancellation = new CancellationTokenSource(TimeSpan.FromSeconds 15.)

                        let pending =
                            WorktreeHost.inspectWorktree data (store.GetWorktree wt.id).Value inspectCancellation.Token

                        try
                            do!
                                eventually 10. "inspection reached rev-list" (fun () ->
                                    File.Exists(Path.Combine(bin, "entered-inspect")))

                            inspectCancellation.Cancel()

                            do!
                                Galatea.TestSupport.throwsTask<OperationCanceledException>
                                    (fun () ->
                                        task {
                                            let! _ = pending.WaitAsync(TimeSpan.FromSeconds 5.)
                                            ()
                                        })
                                    "cancellation after checkout verification reaches the caller"

                            let pid = Int32.Parse(File.ReadAllText(Path.Combine(bin, "pid-inspect")))

                            Expect.throwsT<ArgumentException>
                                (fun () ->
                                    use _git = System.Diagnostics.Process.GetProcessById pid
                                    ())
                                "the Git command has been reaped before cancellation is returned"
                        finally
                            inspectCancellation.Cancel()
                            File.Delete inspectGate

                        for phase in [ "check"; "write" ] do
                            let marker = Path.Combine(bin, "gate-" + phase)
                            File.WriteAllText(marker, "")
                            use cancel = new CancellationTokenSource()

                            let pending =
                                service.WorktreeRequest(
                                    WorktreeRequest.Apply(WorktreeId.create wt.id, AbsolutePath.create (repo), false),
                                    cancel.Token
                                )

                            try
                                do! eventually 10. phase (fun () -> File.Exists(Path.Combine(bin, "entered-" + phase)))

                                Expect.equal
                                    (File.ReadAllText(Path.Combine(repo, "baseline")))
                                    (if phase = "check" then "shared" else "landed")
                                    "physical state when cancelled"

                                cancel.Cancel()
                            finally
                                File.WriteAllText(Path.Combine(bin, "release"), "")

                            let! result = pending.WaitAsync(TimeSpan.FromSeconds 10.)

                            if phase = "check" then
                                Expect.isError result "cancel before mutation"
                            else
                                Expect.isOk result "landed patch reported as applied"

                            File.Delete marker
                            File.Delete(Path.Combine(bin, "release"))
                    finally
                        Environment.SetEnvironmentVariable("PATH", prior)
                })
    )

let private concurrentApply =
    testCaseTask "only one of two sealed candidates can apply to a clean target"
    <| fun () ->
        withTeam (fun _ _ -> []) (fun _ repo root store service _ _ ->
            task {
                let ct = CancellationToken.None

                let candidate name =
                    task {
                        let! acquired = service.Host.AcquireWorktree root.id repo ct
                        let wt = ok acquired
                        File.WriteAllText(Path.Combine(wt.path, name), name)
                        store.SealWorktree(wt.id, Some name, DateTimeOffset.UtcNow) |> ok
                        return wt.id
                    }

                let! ids = Task.WhenAll [| candidate "first"; candidate "second" |]

                let! results =
                    ids
                    |> Array.map (fun id ->
                        service.WorktreeRequest(
                            WorktreeRequest.Apply(WorktreeId.create id, AbsolutePath.create (repo), false),
                            ct
                        ))
                    |> Task.WhenAll

                Expect.hasLength (results |> Array.filter Result.isOk) 1 "one winner"

                Expect.hasLength
                    ([ "first"; "second" ]
                     |> List.filter (fun name -> File.Exists(Path.Combine(repo, name))))
                    1
                    "only winning checkout changed the target"
            })

let private oneShotApply =
    testCaseTask "one-shot writer yields to blind review and applies its winning checkout"
    <| fun () ->
        let respond _ (req: ModelRequest) =
            let spawnReceipt id =
                req.messages
                |> List.tryPick (fun m ->
                    match m.body with
                    | MessageBody.Result(callId, TaskReply.Finished(Outcome.Returned [ Part.Text text ])) when
                        callId = id
                        ->
                        use doc = System.Text.Json.JsonDocument.Parse text
                        Some(doc.RootElement.Clone())
                    | _ -> None)

            match prompt req with
            | Some "start" ->
                [
                    call
                        "writer"
                        "agent_spawn"
                        (JsonElement.Parse """{"prompt":"write","workspace":"worktree","auto_close":true,"wait":true}""")
                ]
            | Some "write" -> [ shell "edit" "printf winner > candidate" ]
            | Some "blind review" ->
                Expect.hasLength req.messages 1 "fresh review"
                Expect.equal (req.tools |> List.map _.name) [ "read" ] "the reviewer can read without shell access"
                [ call "inspect" "read" (TestJson.objectValue [ "path", box ("candidate") ]) ]
            | Some "reply" ->
                match spawnReceipt "writer", spawnReceipt "reviewer" with
                | Some writer, None ->
                    [
                        call
                            "reviewer"
                            "agent_spawn"
                            (TestJson.objectValue
                                [
                                    "prompt", box ("blind review")
                                    "tools", box [ "read" ]
                                    "workspace", box ("readonly_worktree")
                                    "context", box ("fresh")
                                    "worktree_id", box (writer.GetProperty("worktree_id").GetString())
                                    "wait", box (true)
                                ])
                    ]
                | Some writer, Some _ ->
                    [
                        call
                            "accept"
                            "agent_manage"
                            (TestJson.objectValue
                                [
                                    "action", box ("apply")
                                    "session", box (writer.GetProperty("session_id").GetString())
                                    "reclaim", box (true)
                                ])
                    ]
                | _ -> []
            | _ -> []

        withTeam respond (fun _ repo root store _ send _ ->
            task {
                do! send root.id "start"

                for name in [ "writer"; "reviewer" ] do
                    let spawn = receipt store root.id name
                    Expect.isTrue (spawn.GetProperty("auto_close").GetBoolean()) name
                    let child = SessionId(nonNull (spawn.GetProperty("session_id").GetString()))
                    Expect.isTrue (store.Session child).Value.closed "one-shot child closed"

                    if name = "reviewer" then
                        match (store.Tasks child |> List.find (fun t -> t.callId = "inspect")).state with
                        | TaskState.Done(Outcome.Returned parts) ->
                            Expect.stringContains (Part.text parts) "winner" "reviewed sealed file"
                        | other -> failtestf "review failed %O" other

                let applied = receipt store root.id "accept"
                Expect.equal (applied.GetProperty("worktree_state").GetString()) "reclaimed" "applied and reclaimed"
                Expect.equal (File.ReadAllText(Path.Combine(repo, "candidate"))) "winner" "accepted unstaged file"
                Galatea.GitFixture.run repo [ "diff"; "--cached"; "--quiet" ]
            })

let tests =
    testList
        "managed teams"
        [
            testList
                "e2e"
                [
                    writers
                    team
                    presetEffort
                    presetDefaultPrompt
                    peerRelay
                    childReasoningEffort
                    unchangedChild
                    oneShotApply
                ]
            testList
                "integration"
                [
                    controlledApply
                    gitlinkApply
                    ignoredApply
                    applyCancellation
                    concurrentApply
                    reclaimBoundaries
                    startupAndMissing
                    worktreePages
                    pruneMatrix
                    creating
                    backupPublication
                    restored
                    siblingWorktrees
                    peerFiles
                    damagedPeer
                    removedRosterTool
                    spawnRollback
                    groupRollback
                ]
        ]
