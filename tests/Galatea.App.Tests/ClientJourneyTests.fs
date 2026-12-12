module Galatea.App.ClientJourneyTests

open Galatea.Core
open System
open System.Diagnostics
open System.Collections.Concurrent
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.TestSupport
open Galatea.App.TerminalTestFixture
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui

let private waitUnit (work: Task) = task { return! work }

let private settings =
    SettingsFixtures.json
        """{"version":"v1","saved":{"kind":"openai","model":"echo"},"provider_models":{"openai":["echo"]}}"""

let private sessionNotice id selector title state =
    ServerFrame.Event(
        HostEvent.Session
            { QueryResponseFixtures.snapshot id with
                selector = selector
                title = title
                state = state
                stepping = state = SessionRunState.Running
                binding.model = "echo"
                workspace = WorkspaceSnapshot.Dir(Path.GetTempPath(), WorkspaceAccess.ReadWrite)
                context.window_tokens = 10000L
            }
    )

let private nextUserRequest (reader: ClientConnectionFixture) (writer: ClientConnectionFixture) cancellation =
    let rec loop () =
        task {
            let! awaited7 = reader.ReadRequest(cancellation)

            match awaited7 with
            | Request.GetSession(id, target) ->
                do! writer.Notify(writer.DetailReply(id, target), cancellation)
                return! loop ()
            | SettingsRequest(id, body) when TestJson.fieldText "kind" body = "get" ->
                do! writer.NotifyQuery("settings", id, settings, cancellation)
                return! loop ()
            | HistoryRequest(id, _) ->
                do! writer.NotifyQuery("history", id, """{"entries":[]}""", cancellation)
                return! loop ()
            | request -> return request
        }

    loop ()

let private expectNoUserRequest reader writer (cancellation: CancellationToken) =
    task {
        use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
        deadline.CancelAfter(TimeSpan.FromMilliseconds 250.)

        try
            let! request = nextUserRequest reader writer deadline.Token
            return failtestf "Unexpected user request: %O" request
        with :? OperationCanceledException when
            deadline.IsCancellationRequested && not cancellation.IsCancellationRequested ->
            return ()
    }

let private withClientAtWithSettings startupSettings workdir (preferences: ClientPreferences option) check =
    task {
        use peer = new ClientConnectionFixture()
        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 20.)

        let prefRoot =
            preferences
            |> Option.map (fun value ->
                let dir =
                    Path.Combine(Path.GetTempPath(), "galatea-ux-prefs-" + Guid.NewGuid().ToString("N"))

                Directory.CreateDirectory dir |> ignore
                let path = Path.Combine(dir, "tui.json")

                match ClientTestFixture.writePreferences path value with
                | Ok() -> dir, path
                | Error err -> failtestf "Failed to write test preferences: %s" err)

        try
            let reader = peer
            let writer = peer
            let connection = peer.Connection
            let presentation = TestPresentation(width = 110, height = 36)
            let copies = ConcurrentQueue<string>()

            let running =
                TestTerminalClient.runWithPreferences
                    presentation.Device
                    presentation.Attachments
                    (fun text ->
                        copies.Enqueue text
                        Ok())
                    (prefRoot |> Option.map snd)
                    workdir
                    "main"
                    connection
                    cancellation.Token

            return!
                (Galatea.TestSupport.withAsyncCleanup
                    (fun () ->
                        task {
                            let! awaited14 = reader.ReadRequest(cancellation.Token)

                            match awaited14 with
                            | SettingsRequest(id, body) when TestJson.fieldText "kind" body = "get" ->
                                do!
                                    writer.Notify(
                                        ServerFrame.Reply(id, HostReply.Settings(startupSettings)),
                                        cancellation.Token
                                    )
                            | request -> failtestf "Expected startup settings query, got %O" request

                            do! presentation.WaitFor("❯ ", cancellation.Token) |> waitUnit

                            do! presentation.WaitForFocusedRegion("composer", cancellation.Token) |> waitUnit

                            return! check presentation reader writer peer copies cancellation.Token
                        })
                    (fun () ->
                        task {
                            cancellation.Cancel()
                            peer.Disconnect()
                            return! waitUnit running
                        }))
        finally
            cancellation.Cancel()

            prefRoot
            |> Option.iter (fun (dir, _) ->
                if Directory.Exists dir then
                    Directory.Delete(dir, true))
    }

let private withClientAt =
    withClientAtWithSettings (SettingsFixtures.snapshot (Fixtures.parseJson settings))

let private withClientPreferences preferences check =
    withClientAt (Path.GetTempPath()) preferences check

let private withClient check = withClientPreferences None check

let private landingClickTest name startingFocus draft =
    testCaseTask name
    <| fun () ->
        withClientAtWithSettings SettingsFixtures.unconfigured (Path.GetTempPath()) None (fun view _ _ _ _ token ->
            task {
                do! view.WaitFor("Press Enter or /setup", token)
                do! view.TabToMetric(startingFocus, token)

                do!
                    view.ClickControl(
                        "conversation",
                        token,
                        whenFrame =
                            (fun frame ->
                                frame.FocusedNode
                                |> Option.exists (fun node -> matchesMetric startingFocus node.MetricName))
                    )

                do! view.WaitForFocusedMetric(ComposerControl.Editor.key, token)

                if draft <> "" then
                    view.Push draft
                    do! view.WaitForEditorCursor(draft.Length, token)

                    Expect.equal
                        (view.FocusedEditor |> Option.map fst)
                        (Some draft)
                        "click routes typing to the composer"

                view.Push "\r"
                do! view.WaitFor("Download 8 companions", token)
            })

let private todoJourney =
    testList
        "todo journey/unit"
        [
            testCase "client retains checklist across branch updates and collapses it on clear or conversation change"
            <| fun () ->
                let root = QueryResponseFixtures.snapshot "main"
                let branch = QueryResponseFixtures.snapshot "branch"

                let update event state =
                    ClientTransition.update 0L event state |> fst

                let act action = update (ClientEvent.Act action)

                let receive notification =
                    update (ClientEvent.Received notification)

                let note snapshot =
                    receive (ServerFrame.Event(HostEvent.Session snapshot))

                let layout = Composer.layout 80 24

                let todo title =
                    Some
                        [
                            {
                                title = title
                                status = TodoStatus.InProgress
                            }
                        ]

                let a =
                    { root with
                        todos = todo "A"
                        head = Some "before"
                    }

                let b =
                    { root with
                        todos = todo "B"
                        head = Some "after"
                    }

                let compacted = { b with head = Some "summary" }

                let forked =
                    { branch with
                        todos = b.todos
                        head = Some "copied-summary"
                    }

                let initial =
                    ClientState.create (WorkspaceSnapshot.directory root.workspace |> Option.get) root.selector
                    |> note root
                    |> act (ClientAction.TypeComposerText "draft for source")

                Expect.equal (layout initial).todoRows 0 "no checklist yet"
                let expanded = initial |> note a |> act (ClientAction.ToggleTodo root.session)
                Expect.equal (layout expanded).todoRows 2 "update can be expanded"
                let afterSummary = expanded |> note b |> note compacted
                Expect.equal (Composer.todos afterSummary) b.todos.Value "compaction snapshot still has B"
                Expect.equal (layout afterSummary).todoRows 2 "compaction keeps the expansion"

                let reconnected =
                    afterSummary
                    |> update (ClientEvent.Disconnected "transport closed")
                    |> update ClientEvent.Reconnected
                    |> note compacted

                Expect.equal (Composer.todos reconnected) b.todos.Value "reconnect projects committed B"
                let rewound = reconnected |> note a
                Expect.equal (Composer.todos rewound) a.todos.Value "rewind displays A"
                let fork = rewound |> note forked |> act (ClientAction.SelectSession branch.session)
                Expect.equal (Composer.todos fork) b.todos.Value "fork displays its own copied B"
                Expect.equal (layout fork).todoRows 1 "session switch resets expansion"

                let source =
                    fork
                    |> act (ClientAction.ToggleTodo branch.session)
                    |> act (ClientAction.SelectSession root.session)

                Expect.equal (layout source).todoRows 1 "returning to source stays collapsed"
                Expect.equal (ClientState.composerEditor source).Text "draft for source" "source draft stays editable"

                let cleared =
                    source
                    |> act (ClientAction.ToggleTodo root.session)
                    |> note
                        { a with
                            todos = None
                            head = Some "clear"
                        }

                Expect.equal (layout cleared).todoRows 0 "omission on a full snapshot means cleared"
                Expect.isFalse cleared.interaction.todoExpanded "clear resets the disclosure state"
                Expect.equal (ClientState.composerEditor cleared).Text "draft for source" "clear preserves source draft"
        ]

let tests =
    testList
        "client journeys"
        [
            todoJourney
            testList
                "integration"
                [
                    landingClickTest
                        "landing click from the composer keeps Enter on Setup"
                        ComposerControl.Editor.key
                        ""
                    landingClickTest "landing click from Details returns Enter to the composer" "footer.details" ""
                    landingClickTest "landing click accepts the typed /setup command" "footer.details" "/setup"
                    testCaseTask
                        "Profiles opens from slash commands and saves a multiline prompt with standard terminal keys"
                    <| fun () ->
                        withClient (fun presentation reader writer _ _ cancellation ->
                            task {
                                presentation.Push "/profiles\r"
                                let! requested = nextUserRequest reader writer cancellation

                                let id =
                                    match requested with
                                    | Request.Profile(id, ProfileRequest.List) -> id
                                    | other -> failtestf "Expected profile list, got %O" other

                                do!
                                    writer.Notify(
                                        ServerFrame.Reply(id, HostReply.Profile(ProfileReply.Listed [])),
                                        cancellation
                                    )

                                do! presentation.WaitForFocusedMetric("profiles:list", cancellation)
                                presentation.Push "n"

                                do!
                                    presentation.WaitForFocusedMetric(
                                        "profile-detail:entry:detail:profile:name",
                                        cancellation
                                    )

                                presentation.Push "reviewer"

                                do!
                                    presentation.TabToMetric(
                                        "profile-detail:entry:detail:profile:system-prompt",
                                        cancellation
                                    )

                                presentation.Push "first line\rsecond line"
                                do! presentation.TabToMetric("profile-detail:button:detail:save", cancellation)
                                presentation.Push "\r"

                                let! requested = nextUserRequest reader writer cancellation

                                let id, saved =
                                    match requested with
                                    | Request.Profile(id, ProfileRequest.Save profile) -> id, profile
                                    | other -> failtestf "Expected profile save, got %O" other

                                Expect.equal saved.name "reviewer" "name is entered through the real terminal editor"

                                Expect.equal
                                    saved.system_prompt
                                    "first line\nsecond line"
                                    "plain Enter is a newline in profile prompts"

                                do!
                                    writer.Notify(
                                        ServerFrame.Reply(id, HostReply.Profile(ProfileReply.Saved saved)),
                                        cancellation
                                    )

                                do! presentation.TabToMetric("profile-detail:button:detail:start", cancellation)
                                presentation.Push "\r"
                                do! presentation.WaitForFocusedRegion("composer", cancellation)
                                presentation.Push "hello\r"
                                let! requested = nextUserRequest reader writer cancellation

                                match requested with
                                | Request.Message {
                                                      target = MessageTarget.Selector(selector, setup)
                                                  } ->
                                    Expect.notEqual selector "main" "Start Session chooses a new selector"

                                    Expect.equal
                                        setup.profile
                                        (Some "reviewer")
                                        "draft creation sends the saved profile"
                                | other -> failtestf "Expected a new Session message, got %O" other
                            })

                    testCaseTask "permission glyph and datum stay consistent for all modes in the terminal"
                    <| fun () ->
                        withClient (fun presentation _ writer _ _ cancellation ->
                            task {
                                let session =
                                    match sessionNotice "modes" "main" (Some "Mode test") SessionRunState.Idle with
                                    | ServerFrame.Event(HostEvent.Session snapshot) -> snapshot
                                    | _ -> failtest "Expected Session fixture."

                                let mutable colors = []

                                for mode, label in
                                    [
                                        PermissionMode.Default, "default"
                                        PermissionMode.Plan, "plan"
                                        PermissionMode.Bypass, "bypass"
                                    ] do
                                    do!
                                        writer.Notify(
                                            ServerFrame.Event(
                                                HostEvent.Session
                                                    { session with
                                                        binding =
                                                            { session.binding with
                                                                permission_mode = mode
                                                            }
                                                    }
                                            ),
                                            cancellation
                                        )

                                    let! frame, x, y =
                                        presentation.WaitForFrame(
                                            "permission label in the supporting row",
                                            (fun frame ->
                                                frame.ClippedBounds "footer.supporting"
                                                |> Option.bind (fun bounds -> frame.FindText(label, within = bounds))
                                                |> Option.map (fun (x, y) -> frame, x, y)),
                                            cancellation
                                        )

                                    let editor = frame.Bounds "composer:editor" |> Option.get
                                    let horizon = frame.Bounds "composer:horizon" |> Option.get
                                    let modeColor = (frame.Cell(x, y) |> Option.get).Foreground
                                    let promptColor = (frame.Cell(editor.X, editor.Y) |> Option.get).Foreground
                                    Expect.equal modeColor promptColor "prompt and label share a semantic color"
                                    colors <- modeColor :: colors

                                    Expect.isNone
                                        (frame.FindText("Plan · read-only", within = horizon))
                                        "Plan badge stays absent"

                                Expect.equal
                                    (List.distinct colors |> List.length)
                                    3
                                    "each permission mode has a distinct color"
                            })

                    testCaseTask "active delegated preview leaves the strip when the child settles"
                    <| fun () ->
                        withClient (fun presentation _ writer _ _ cancellation ->
                            task {
                                let root =
                                    match sessionNotice "root" "main" (Some "Root") SessionRunState.Idle with
                                    | ServerFrame.Event(HostEvent.Session snapshot) -> snapshot
                                    | _ -> failtest "Expected Session fixture."

                                let child =
                                    { root with
                                        session = "worker"
                                        selector = "worker"
                                        parent = Some root.session
                                        title = None
                                        preview = "Audit delegates"
                                        state = SessionRunState.Running
                                    }

                                do! writer.Notify(ServerFrame.Event(HostEvent.Session root), cancellation)

                                for worker in
                                    [
                                        child
                                        { child with
                                            state = SessionRunState.Waiting
                                            preview = "Needs approval"
                                        }
                                    ] do
                                    do! writer.Notify(ServerFrame.Event(HostEvent.Session worker), cancellation)

                                    let! frame, bounds =
                                        presentation.WaitForFrame(
                                            "delegated preview row",
                                            (fun frame ->
                                                frame.Bounds "strip.child:worker"
                                                |> Option.filter (fun bounds ->
                                                    frame.FindText(worker.preview, within = bounds).IsSome)
                                                |> Option.map (fun bounds -> frame, bounds)),
                                            cancellation
                                        )

                                    let rows = frame.Screen.Split('\n')

                                    Expect.isFalse (rows[bounds.Y].Contains "New session") "no empty-title fallback"

                                do!
                                    writer.Notify(
                                        ServerFrame.Event(
                                            HostEvent.Session
                                                { child with
                                                    state = SessionRunState.Idle
                                                }
                                        ),
                                        cancellation
                                    )

                                do!
                                    presentation.WaitUntil(
                                        "idle worker leaves the strip",
                                        (fun () -> (presentation.Bounds "strip.child:worker").IsNone),
                                        cancellation,
                                        timeout = TimeSpan.FromSeconds 5.
                                    )
                            })

                    testCaseTask "Shift+Tab cycles Session mode and navigates the Alt+P picker"
                    <| fun () ->
                        withClient (fun presentation reader writer _ _ cancellation ->
                            task {
                                let session =
                                    match sessionNotice "keys" "main" (Some "Key bindings") SessionRunState.Idle with
                                    | ServerFrame.Event(HostEvent.Session snapshot) -> snapshot
                                    | _ -> failtest "Expected Session fixture."

                                do! writer.Notify(ServerFrame.Event(HostEvent.Session session), cancellation)
                                do! presentation.WaitFor("Key bindings", cancellation)
                                presentation.Push("\u001b[Z")

                                let! request = nextUserRequest reader writer cancellation

                                match request with
                                | Request.Control(_, ControlRequest.Bind("keys", change)) ->
                                    Expect.equal
                                        change.permission_mode
                                        (Some PermissionMode.Plan)
                                        "Shift+Tab selects Plan"
                                | other -> failtestf "Expected permission binding, got %O" other

                                do!
                                    writer.Notify(
                                        ServerFrame.Event(
                                            HostEvent.Session
                                                { session with
                                                    binding =
                                                        { session.binding with
                                                            permission_mode = PermissionMode.Plan
                                                        }
                                                }
                                        ),
                                        cancellation
                                    )

                                do! presentation.WaitFor("plan", cancellation) |> waitUnit
                                presentation.Push("\u001bp")

                                let! model = reader.ReadRequest(cancellation)

                                match model with
                                | Request.Settings(id, SettingsRequest.Get None) ->
                                    do! writer.NotifyQuery("settings", id, settings, cancellation)
                                | other -> failtestf "Expected model picker settings, got %O" other

                                match! reader.ReadRequest(cancellation) with
                                | Request.Settings(id, SettingsRequest.AvailableModels(Some provider)) when
                                    provider.value = "openai"
                                    ->
                                    do!
                                        writer.Notify(
                                            ServerFrame.Reply(
                                                id,
                                                HostReply.AvailableModels(
                                                    {
                                                        provider = Some "openai"
                                                        models = []
                                                    }
                                                )
                                            ),
                                            cancellation
                                        )
                                | other -> failtestf "Expected OpenAI discovery, got %O" other

                                do! presentation.WaitFor("No models returned by openai", cancellation)
                                do! presentation.WaitFor("Select model", cancellation) |> waitUnit
                                do! presentation.WaitForFocusedMetric("model-picker:list", cancellation)
                                presentation.Push("\u001b[Z")
                                let! scope = presentation.WaitForPanelScope(cancellation)
                                do! presentation.WaitForFocusedMetric(scope.key "scroll", cancellation)
                                do! expectNoUserRequest reader writer cancellation
                                presentation.Push("\u001b")
                                do! presentation.WaitForFocusedRegion("composer", cancellation) |> waitUnit
                            })

                    testCaseTask "Ctrl+R filters past prompts, navigates matches and restores the draft focus"
                    <| fun () ->
                        withClient (fun presentation reader writer _ _ cancellation ->
                            task {
                                do!
                                    writer.Notify(
                                        sessionNotice "history" "main" None SessionRunState.Idle,
                                        cancellation
                                    )

                                for sequence, id, parent, prompt in
                                    [
                                        1L, "one", None, "review older"
                                        2L, "two", Some "one", "unrelated"
                                        3L, "three", Some "two", "review newest"
                                        4L, "four", Some "three", "review newest"
                                    ] do
                                    do!
                                        writer.Notify(
                                            ServerFrame.Event(
                                                HostEvent.Message(
                                                    HistoryResponseFixtures.user "history" id parent sequence prompt
                                                )
                                            ),
                                            cancellation
                                        )

                                do! presentation.WaitFor("review newest", cancellation) |> waitUnit
                                presentation.Push("unfinished\u0012")

                                let! tray, horizon =
                                    presentation.WaitForFrame(
                                        "history search anchored to the focused composer",
                                        (fun frame ->
                                            match frame.Bounds "history.tray", frame.Bounds "composer:horizon" with
                                            | Some tray, Some horizon when
                                                frame.ScreenContains "Search history…"
                                                && frame.FocusedNode
                                                   |> Option.exists (fun node -> node.MetricName = "composer:editor")
                                                ->
                                                Some(tray, horizon)
                                            | _ -> None),
                                        cancellation
                                    )

                                Expect.equal tray.Bottom horizon.Y "tray is anchored above the composer"
                                Expect.isLessThanOrEqual tray.Height 6 "history tray is capped"

                                presentation.Push("REVIEW")

                                do!
                                    presentation.WaitUntil(
                                        "filter text stays focused",
                                        (fun () -> presentation.FocusedEditor = Some("REVIEW", 6)),
                                        cancellation,
                                        timeout = TimeSpan.FromSeconds 5.
                                    )

                                do! presentation.WaitFor("❯ review newest", cancellation) |> waitUnit
                                presentation.Push("\u0012")
                                do! presentation.WaitFor("❯ review older", cancellation) |> waitUnit
                                presentation.Push("\u001b[B")
                                do! presentation.WaitFor("❯ review newest", cancellation) |> waitUnit
                                presentation.Push("\u001b")
                                do! presentation.WaitForFocusedMetric("composer:editor", cancellation)

                                do!
                                    presentation.WaitUntil(
                                        "cancel restores draft",
                                        (fun () -> presentation.FocusedEditor = Some("unfinished", 10)),
                                        cancellation,
                                        timeout = TimeSpan.FromSeconds 5.
                                    )

                                presentation.Push("\u0012")
                                do! presentation.WaitFor("Search history…", cancellation) |> waitUnit

                                presentation.Push("older\r")

                                do!
                                    presentation.WaitUntil(
                                        "Enter recalls exact text and restores composer focus",
                                        (fun () ->
                                            presentation.FocusedNode
                                            |> Option.exists (fun node -> node.MetricName = "composer:editor")
                                            && presentation.FocusedEditor = Some("review older", 12)),
                                        cancellation,
                                        timeout = TimeSpan.FromSeconds 5.
                                    )

                                presentation.Push("\u0012newest")
                                do! presentation.WaitFor("❯ review newest", cancellation) |> waitUnit

                                let! tray =
                                    presentation.WaitForDisplayed(
                                        "history.tray",
                                        (fun node _ ->
                                            if node.Element.PointerRowKeys = [ Some "review newest" ] then
                                                Some node.Clip
                                            else
                                                None),
                                        cancellation
                                    )

                                presentation.ClickAt(tray.X + 3, tray.Y)

                                do!
                                    presentation.WaitUntil(
                                        "click loads a history match",
                                        (fun () ->
                                            presentation.FocusedEditor = Some("review newest", 13)
                                            && (presentation.Bounds "history.tray").IsNone),
                                        cancellation,
                                        timeout = TimeSpan.FromSeconds 5.
                                    )

                                do! expectNoUserRequest reader writer cancellation
                            })

                    testCaseTask "the footer folder opens and closes the local folder picker"
                    <| fun () ->
                        task {
                            let workspace = Directory.CreateTempSubdirectory("galatea-wave2-cd-")

                            try
                                let destination = workspace.CreateSubdirectory("child")

                                do!
                                    withClientAt workspace.FullName None (fun presentation _ _ _ _ cancellation ->
                                        task {
                                            do! presentation.ClickControl("footer.workdir", cancellation)
                                            do! presentation.WaitFor("Select this folder", cancellation) |> waitUnit
                                            do! presentation.WaitFor("child", cancellation) |> waitUnit
                                            presentation.Push("\u001b")
                                            do! presentation.WaitForFocusedMetric("composer:editor", cancellation)

                                            do!
                                                presentation.ClickControl(
                                                    "footer.workdir",
                                                    cancellation,
                                                    whenFrame =
                                                        (fun frame ->
                                                            frame.FocusedNode
                                                            |> Option.exists (fun node ->
                                                                node.MetricName = "composer:editor")
                                                            && not (frame.ScreenContains "Select this folder"))
                                                )

                                            do!
                                                presentation.WaitForFrame(
                                                    "reopened folder picker with the child selected",
                                                    (fun frame ->
                                                        if
                                                            (frame.FocusedNode
                                                             |> Option.exists (fun node ->
                                                                 matchesMetric "path-picker:list" node.MetricName))
                                                            && (frame.FocusedListItem
                                                                |> Option.exists (fun row ->
                                                                    row.EndsWith("child/", StringComparison.Ordinal)))
                                                            && not (frame.ScreenContains "Reading local filesystem")
                                                        then
                                                            Some()
                                                        else
                                                            None),
                                                    cancellation
                                                )

                                            presentation.Push("\r")
                                            do! presentation.WaitFor(destination.FullName, cancellation) |> waitUnit

                                            do!
                                                presentation.ClickText(
                                                    "Select this folder",
                                                    cancellation,
                                                    whenFrame =
                                                        (fun frame -> frame.ScreenContains destination.FullName)
                                                )

                                            do! presentation.WaitForFocusedMetric("composer:editor", cancellation)

                                            do!
                                                presentation.WaitFor(
                                                    "Working directory: " + destination.FullName,
                                                    cancellation
                                                )
                                                |> waitUnit
                                        })
                            finally
                                workspace.Delete(true)
                        }

                    testCaseTask "typing @ lists local paths before further input"
                    <| fun () ->
                        task {
                            let workspace = Directory.CreateTempSubdirectory("galatea-completion-")

                            try
                                File.WriteAllText(Path.Combine(workspace.FullName, "first.txt"), "")
                                File.WriteAllText(Path.Combine(workspace.FullName, "second.txt"), "")

                                do!
                                    withClientAt workspace.FullName None (fun presentation reader writer _ _ token ->
                                        task {
                                            presentation.Push("@")
                                            do! presentation.WaitFor("first.txt", token) |> waitUnit
                                            do! presentation.WaitFor("second.txt", token) |> waitUnit

                                            presentation.Push("se")
                                            do! presentation.WaitForAbsent("first.txt", token) |> waitUnit
                                            do! presentation.WaitFor("second.txt", token) |> waitUnit
                                            presentation.Push("\r")

                                            do!
                                                presentation.WaitUntil(
                                                    "the completed path in the draft",
                                                    (fun () ->
                                                        presentation.FocusedEditor |> Option.map fst =
                                                            Some "@second.txt "),
                                                    token,
                                                    timeout = TimeSpan.FromSeconds 5.
                                                )

                                            do! expectNoUserRequest reader writer token
                                        })
                            finally
                                workspace.Delete(true)
                        }

                    testCaseTask "offline footer offers reconnect instead of an unavailable Send action"
                    <| fun () ->
                        task {
                            do!
                                withClientAtWithSettings
                                    SettingsFixtures.unconfigured
                                    (Path.GetTempPath())
                                    None
                                    (fun presentation _ _ peer _ cancellation ->
                                        task {
                                            do!
                                                presentation.WaitFor(
                                                    "No model configured · Enter or /setup",
                                                    cancellation
                                                )
                                                |> waitUnit

                                            do! presentation.ClickText("Details", cancellation)
                                            do! presentation.WaitFor("Hide notice", cancellation) |> waitUnit
                                            do! presentation.ClickText("Hide notice", cancellation)
                                            presentation.Push "\u001b"
                                            do! presentation.WaitForFocusedRegion("composer", cancellation) |> waitUnit
                                            do! presentation.WaitFor("? keys", cancellation) |> waitUnit

                                            let footerGeometry (frame: TestFrame) =
                                                (frame.Bounds "composer:horizon" |> Option.get).Y,
                                                (frame.Bounds "composer:editor" |> Option.get).Y,
                                                (frame.Bounds "footer.supporting" |> Option.get).Y

                                            let withText label =
                                                presentation.WaitForFrame(
                                                    $"footer showing {label}",
                                                    (fun frame ->
                                                        if frame.ScreenContains label then Some frame else None),
                                                    cancellation
                                                )

                                            let! idle = withText "? keys"
                                            let idleGeometry = footerGeometry idle
                                            let idleRows = idle.Screen.Split('\n')

                                            Expect.isTrue
                                                (idleRows[idleRows.Length - 1].Contains "─")
                                                "datum closes the composer on the final row"

                                            peer.Disconnect()
                                            let! offline = withText "Offline"

                                            Expect.equal
                                                (footerGeometry offline)
                                                idleGeometry
                                                "offline notice reuses the idle footer geometry"

                                            let rows = offline.Screen.Split('\n')

                                            Expect.isTrue
                                                (rows[rows.Length - 1].Contains "─")
                                                "notice illuminates the same datum row"

                                            let horizon = offline.Bounds "composer:horizon" |> Option.get
                                            let point = offline.FindText("Offline", within = horizon)
                                            Expect.isSome point "disconnected state remains above the composer"
                                            let x, y = point.Value

                                            Expect.isTrue
                                                ((offline.Cell(x, y) |> Option.get).Foreground.HasValue)
                                                "disconnected state has attention color when the background is unknown"

                                            do! presentation.ClickText("Details", cancellation)
                                            do! presentation.WaitFor("Hide notice", cancellation) |> waitUnit
                                            do! presentation.ClickText("Hide notice", cancellation)
                                            presentation.Push "\u001b"

                                            let! closed =
                                                presentation.WaitForFrame(
                                                    "dismissed notice and visible composer",
                                                    (fun frame ->
                                                        if
                                                            not (frame.ScreenContains "Hide notice")
                                                            && (frame.Bounds "composer:horizon").IsSome
                                                        then
                                                            Some frame
                                                        else
                                                            None),
                                                    cancellation
                                                )

                                            Expect.equal
                                                (footerGeometry closed)
                                                idleGeometry
                                                "dismissing notice preserves footer geometry"

                                            do! presentation.TabToMetric("composer:editor", cancellation)
                                            presentation.Push("offline draft")

                                            do!
                                                presentation.WaitUntil(
                                                    "offline draft entered",
                                                    (fun () -> presentation.FocusedEditor = Some("offline draft", 13)),
                                                    cancellation,
                                                    timeout = TimeSpan.FromSeconds 5.
                                                )

                                            do! presentation.WaitFor("Reconnect", cancellation) |> waitUnit

                                            Expect.isFalse
                                                (presentation.Screen.Contains "Enter send")
                                                "hint omits unavailable backend action"

                                            Expect.stringContains
                                                presentation.Screen
                                                "Offline"
                                                "hint explains retained work"

                                            do! presentation.TabToMetric("footer.reconnect", cancellation)
                                            presentation.Push("\r")

                                            do!
                                                presentation.WaitFor("No reconnect was scripted.", cancellation)
                                                |> waitUnit

                                            do! presentation.ClickText("Details", cancellation)
                                            do! presentation.WaitFor("Hide notice", cancellation) |> waitUnit
                                            do! presentation.ClickText("Hide notice", cancellation)
                                            presentation.Push "\u001b"

                                            do! presentation.WaitForAbsent("◇ Alerts", cancellation) |> waitUnit

                                            do! presentation.TabToMetric("composer:editor", cancellation)

                                            Expect.equal
                                                presentation.FocusedEditor
                                                (Some("offline draft", 13))
                                                "recovery keeps the draft"

                                            presentation.Push("\r")

                                            do! presentation.WaitFor("Reconnect to send.", cancellation) |> waitUnit


                                            return
                                                Expect.equal
                                                    presentation.FocusedEditor
                                                    (Some("offline draft", 13))
                                                    "refusal preserves editor"
                                        })

                        }
                    testCaseTask "blocked draft keeps its Status action through keyboard focus and activation"
                    <| fun () ->
                        task {
                            do!
                                withClient (fun presentation _ writer _ _ cancellation ->
                                    task {
                                        presentation.Push("\u0010warnings\r")
                                        do! presentation.WaitFor("No unresolved notices.", cancellation) |> waitUnit
                                        presentation.Push("\u001b")

                                        do! presentation.WaitForFocusedRegion("composer", cancellation) |> waitUnit


                                        do!
                                            writer.Notify(
                                                sessionNotice
                                                    "ended"
                                                    "main"
                                                    (Some "Finished work")
                                                    SessionRunState.Closed,
                                                cancellation
                                            )

                                        presentation.Push("retained draft")
                                        do! presentation.WaitFor("Cannot send:", cancellation) |> waitUnit
                                        do! presentation.TabToMetric("footer.status", cancellation)
                                        presentation.Push("\r")
                                        do! presentation.WaitFor("◇ Status", cancellation) |> waitUnit
                                        presentation.Push("\u001b")

                                        do! presentation.WaitForAbsent("◇ Status", cancellation) |> waitUnit

                                        do! presentation.TabToMetric("composer:editor", cancellation)

                                        return
                                            Expect.equal
                                                presentation.FocusedEditor
                                                (Some("retained draft", 14))
                                                "inspecting the blocker preserves the unsent draft"
                                    })

                        }
                    testCaseTask "narrow footer keeps attention actionable and explains active submission"
                    <| fun () ->
                        task {
                            do!
                                withClient (fun presentation reader writer _ _ cancellation ->
                                    task {
                                        presentation.Push("\u0010warnings\r")
                                        do! presentation.WaitFor("No unresolved notices.", cancellation) |> waitUnit
                                        presentation.Push("\u001b")

                                        do! presentation.WaitForFocusedRegion("composer", cancellation) |> waitUnit


                                        do!
                                            writer.Notify(
                                                sessionNotice
                                                    "active"
                                                    "main"
                                                    (Some "Current work")
                                                    SessionRunState.Running,
                                                cancellation
                                            )


                                        do!
                                            writer.Notify(
                                                sessionNotice
                                                    "waiting"
                                                    "waiting"
                                                    (Some "Needs attention")
                                                    SessionRunState.Waiting,
                                                cancellation
                                            )

                                        presentation.Push("keep this draft")

                                        do! presentation.WaitFor("Enter queue", cancellation) |> waitUnit

                                        presentation.Resize(40, 16)

                                        let! narrow, attention, horizon =
                                            presentation.WaitForFrame(
                                                "narrow attention control in the composer horizon",
                                                (fun frame ->
                                                    match
                                                        frame.Bounds "status.attention",
                                                        frame.Bounds "composer:horizon"
                                                    with
                                                    | Some attention, Some horizon when
                                                        frame.Size = struct (40, 16)
                                                        && frame.ScreenContains "Enter queue"
                                                        && frame.ScreenContains "!1"
                                                        ->
                                                        Some(frame, attention, horizon)
                                                    | _ -> None),
                                                cancellation
                                            )

                                        Expect.equal attention.Y horizon.Y "attention is in the horizon row"
                                        Expect.equal attention.Right horizon.Right "attention is right aligned"

                                        Expect.stringContains
                                            narrow.Screen
                                            "Esc interrupt"
                                            "narrow footer still names interruption"

                                        do!
                                            presentation.ClickControl(
                                                "status.attention",
                                                cancellation,
                                                whenFrame =
                                                    (fun frame ->
                                                        frame.Size = struct (40, 16) && frame.ScreenContains "!1")
                                            )

                                        let! awaited28 = nextUserRequest reader writer cancellation

                                        match awaited28 with
                                        | Request.Sessions(id, payload) ->
                                            Expect.equal payload.attention_only true "attention is a backend filter"
                                            do! writer.NotifyQuery("sessions", id, "{\"entries\":[]}", cancellation)
                                        | request -> failtestf "Expected attention Sessions query, got %O" request

                                        do! presentation.WaitFor("No matching sessions.", cancellation) |> waitUnit

                                        presentation.Push("\u001b")
                                        do! presentation.WaitFor("keep this draft", cancellation) |> waitUnit

                                        do!
                                            presentation.WaitUntil(
                                                "attention source focus restored",
                                                (fun () ->
                                                    presentation.FocusedNode
                                                    |> Option.exists (fun node ->
                                                        node.MetricName = "status.attention")),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )

                                        do! presentation.TabToMetric("composer:editor", cancellation)

                                        return!
                                            presentation.WaitUntil(
                                                "draft restored after attention",
                                                (fun () -> presentation.FocusedEditor = Some("keep this draft", 15)),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )

                                    })

                        }
                    testCaseTask "local commands stream without terminal handoff and cancellation keeps the draft"
                    <| fun () ->
                        task {
                            if OperatingSystem.IsLinux() then
                                do!
                                    withClient (fun presentation reader writer _ _ cancellation ->
                                        task {
                                            let device = presentation.Device :?> Galatea.Terminal.TestTerminalDevice
                                            let starts = device.Starts
                                            let outputStart = presentation.Output.Length
                                            presentation.Push("!printf '%s%s' LIVE _OUTPUT; sleep 30\r")
                                            do! presentation.WaitFor("LIVE_OUTPUT", cancellation) |> waitUnit

                                            do! presentation.WaitFor("running · User shell", cancellation) |> waitUnit

                                            presentation.Push("next command")

                                            do!
                                                presentation.WaitUntil(
                                                    "editable input while command runs",
                                                    (fun () ->
                                                        presentation.FocusedEditor |> Option.map fst =
                                                            Some "next command"),
                                                    cancellation,
                                                    timeout = TimeSpan.FromSeconds 5.
                                                )

                                            presentation.Resize(90, 28)
                                            presentation.Push("\u0003")
                                            do! presentation.WaitFor("Interrupted", cancellation) |> waitUnit

                                            Expect.isFalse
                                                (presentation.Screen.Contains("Command:", StringComparison.Ordinal))
                                                "shell entry omits the routine command metadata preamble"

                                            Expect.isFalse
                                                (presentation.Screen.Contains("Output:", StringComparison.Ordinal))
                                                "shell entry displays output without a wrapper"

                                            Expect.equal device.Starts starts "command never restarts the UI terminal"
                                            let rendered = presentation.Output.Substring outputStart

                                            Expect.isFalse
                                                (rendered.Contains "\u001b[?1049l")
                                                "command never leaves the alternate screen"

                                            Expect.equal
                                                (presentation.FocusedEditor |> Option.map fst)
                                                (Some "next command")
                                                "interrupt preserves newer draft"

                                            let! awaited35 = nextUserRequest reader writer cancellation

                                            match awaited35 with
                                            | Request.Message message ->
                                                Expect.isTrue message.context_only "result does not wake the model"

                                                Expect.stringContains
                                                    message.text
                                                    "LIVE_OUTPUT"
                                                    "captured output shared"

                                                return!
                                                    writer.Notify(
                                                        ServerFrame.Reply(
                                                            message.id,
                                                            HostReply.Accepted(
                                                                AdmissionKind.Message,
                                                                "session-id",
                                                                "shell-input",
                                                                1L
                                                            )
                                                        ),
                                                        cancellation
                                                    )

                                            | other -> return failtestf "Expected shared shell result, got %O" other
                                        })

                        }

                    testCaseTask "Shell exits through empty Backspace and Escape without losing drafts"
                    <| fun () ->
                        task {
                            do!
                                withClient (fun presentation reader writer _ _ cancellation ->
                                    task {
                                        let shellVisible () =
                                            presentation.Bounds "composer:sharing" |> Option.isSome

                                        let draft expected =
                                            task {
                                                return!
                                                    presentation.WaitUntil(
                                                        ("draft " + expected),
                                                        (fun () ->
                                                            presentation.FocusedEditor |> Option.map fst =
                                                                Some expected),
                                                        cancellation,
                                                        timeout = TimeSpan.FromSeconds 5.
                                                    )

                                            }

                                        let enter () =
                                            task {
                                                presentation.Push("\u0001!")

                                                return!
                                                    presentation.WaitUntil(
                                                        "Shell controls",
                                                        shellVisible,
                                                        cancellation,
                                                        timeout = TimeSpan.FromSeconds 5.
                                                    )

                                            }

                                        let exited () =
                                            task {
                                                do!
                                                    presentation.WaitUntil(
                                                        "message mode",
                                                        (fun () -> not (shellVisible ())),
                                                        cancellation,
                                                        timeout = TimeSpan.FromSeconds 5.
                                                    )

                                                do! draft "message draft"

                                                return
                                                    Expect.equal
                                                        presentation.FocusedRegion
                                                        (Some "composer")
                                                        "focus returns to input"
                                            }

                                        presentation.Push("message draft")
                                        do! draft "message draft"
                                        do! enter ()
                                        do! draft ""
                                        presentation.Push("\u007f")
                                        do! exited ()
                                        do! enter ()
                                        presentation.Push("ab")
                                        do! draft "ab"
                                        presentation.Push("\u007f")
                                        do! draft "a"
                                        Expect.isTrue (shellVisible ()) "Backspace edits a nonempty shell draft"
                                        presentation.Push("\u0001\u007f")
                                        do! draft "a"

                                        Expect.isTrue
                                            (shellVisible ())
                                            "Backspace at the start of existing text does not change mode"

                                        presentation.Push("\u001b")
                                        do! exited ()
                                        do! enter ()
                                        do! draft "a"
                                        presentation.Push("\u0005\u007f")
                                        do! draft ""
                                        Expect.isTrue (shellVisible ()) "deleting the final character keeps Shell mode"
                                        presentation.Push("\u007f")
                                        do! exited ()
                                        do! enter ()
                                        presentation.Push("kept command")
                                        do! draft "kept command"
                                        presentation.Resize(40, 16)

                                        do!
                                            presentation.WaitUntil(
                                                "compact shell controls",
                                                (fun () ->
                                                    presentation.ScreenContains "! Shell"
                                                    && presentation.ScreenContains "Share output: on"
                                                    && presentation.ScreenContains "Esc exit"),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )

                                        Expect.isNone
                                            (presentation.Bounds "composer:message-mode")
                                            "the removed button has no focus or pointer target"

                                        presentation.Push("\u001b")
                                        do! exited ()
                                        do! enter ()
                                        do! draft "kept command"
                                        presentation.Push("\u001b")
                                        do! exited ()
                                        return! expectNoUserRequest reader writer cancellation
                                    })

                        }

                    testCaseTask "Question mark opens Shortcuts only from empty chat input"
                    <| fun () ->
                        task {
                            do!
                                withClient (fun presentation reader writer _ _ cancellation ->
                                    task {
                                        do! presentation.WaitFor("? keys", cancellation) |> waitUnit
                                        presentation.Resize(140, 40)
                                        presentation.Push("?")
                                        do! presentation.WaitFor("Reading & stage", cancellation) |> waitUnit
                                        let helpKey = ComposerTray.shortcutsKey
                                        let! wide = presentation.WaitForBounds(helpKey, cancellation)
                                        Expect.equal wide.Height (ComposerTray.shortcutHeight 140 - 1) "wide grid fits"
                                        do! presentation.WaitFor("[Esc Close]", cancellation) |> waitUnit

                                        Expect.isSome
                                            (presentation.Bounds ComposerControl.Editor.key)
                                            "inline help retains the composer"

                                        presentation.Resize(60, 24)

                                        do!
                                            presentation.WaitUntil(
                                                "single-column shortcut tray after resize",
                                                (fun () ->
                                                    presentation.Bounds helpKey
                                                    |> Option.exists (fun bounds -> bounds.Height = 16)),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )

                                        presentation.Resize(40, 12)

                                        do!
                                            presentation.WaitUntil(
                                                "compact scrollable shortcut tray",
                                                (fun () ->
                                                    presentation.Bounds helpKey
                                                    |> Option.exists (fun bounds -> bounds.Height = 4)),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )

                                        presentation.Push("\u001b[B")
                                        do! presentation.WaitForAbsent("Commands & modes", cancellation)
                                        presentation.Push(String.replicate 30 "\u001b[6~")
                                        do! presentation.WaitFor("Tab (stage)", cancellation) |> waitUnit
                                        presentation.Push(String.replicate 30 "\u001b[5~")
                                        do! presentation.WaitFor("Commands & modes", cancellation) |> waitUnit
                                        presentation.Push(String.replicate 30 "\u001b[6~")
                                        do! presentation.WaitFor("Tab (stage)", cancellation) |> waitUnit
                                        presentation.Push("x")

                                        do!
                                            presentation.WaitUntil(
                                                "editing dismisses shortcuts",
                                                (fun () ->
                                                    presentation.FocusedEditor = Some("x", 1)
                                                    && (presentation.Bounds helpKey).IsNone),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )

                                        presentation.Push("\u0003")
                                        presentation.Resize(80, 24)
                                        presentation.Push("?")
                                        do! presentation.WaitFor("Commands & modes", cancellation) |> waitUnit
                                        presentation.Push("\u001b")
                                        do! presentation.WaitForFocusedRegion("composer", cancellation) |> waitUnit

                                        Expect.equal
                                            presentation.FocusedEditor
                                            (Some("", 0))
                                            "the shortcut leaves no draft"

                                        presentation.Push("Hi?")

                                        do!
                                            presentation.WaitUntil(
                                                "literal question mark",
                                                (fun () -> presentation.FocusedEditor = Some("Hi?", 3)),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )

                                        Expect.isFalse
                                            (presentation.ScreenContains "Commands & modes")
                                            "Help stays closed"

                                        presentation.Push("\u0003\u001b[200~?\u001b[201~")

                                        do!
                                            presentation.WaitUntil(
                                                "literal question mark in paste",
                                                (fun () -> presentation.FocusedEditor = Some("?", 1)),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )

                                        presentation.Push("\u0003!?")

                                        do!
                                            presentation.WaitUntil(
                                                "literal question mark in shell",
                                                (fun () ->
                                                    presentation.ScreenContains "! Shell"
                                                    && presentation.FocusedEditor = Some("?", 1)),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )

                                        return! expectNoUserRequest reader writer cancellation
                                    })
                        }

                    testCaseTask "Stop tasks and exit waits for the host shutdown reply"
                    <| fun () ->
                        task {
                            do!
                                withClient (fun presentation reader writer _ _ cancellation ->
                                    task {
                                        do!
                                            writer.Notify(
                                                ServerFrame.Event(
                                                    HostEvent.Host
                                                        {
                                                            storeId = "fixture"
                                                            instance = "fixture"

                                                        }
                                                ),
                                                cancellation
                                            )

                                        do!
                                            writer.Notify(
                                                sessionNotice
                                                    "running"
                                                    "main"
                                                    (Some "Running chat")
                                                    SessionRunState.Running,
                                                cancellation
                                            )

                                        do! presentation.WaitFor("Running chat", cancellation) |> waitUnit
                                        presentation.Push("\u0010quit\r")

                                        do!
                                            presentation.WaitFor("Background tasks are running.", cancellation)
                                            |> waitUnit

                                        do!
                                            presentation.WaitFor("Stopping tasks stops the host", cancellation)
                                            |> waitUnit

                                        do! presentation.WaitFor("Leave running", cancellation) |> waitUnit
                                        let! scope = presentation.WaitForPanelScope(cancellation)
                                        do! presentation.TabToMetric(scope.key "stop", cancellation)

                                        let outputStart = presentation.Output.Length

                                        let restored () =
                                            presentation.Output.Substring(outputStart).Contains "\u001b[?1049l"

                                        presentation.Push("\r")
                                        let! request = nextUserRequest reader writer cancellation

                                        match request with
                                        | Request.QuitAgent id ->
                                            do!
                                                writer.Notify(
                                                    ServerFrame.Reply("unrelated", HostReply.Quitting),
                                                    cancellation
                                                )

                                            do! expectNoUserRequest reader writer cancellation
                                            Expect.isFalse (restored ()) "an unrelated reply leaves the window open"
                                            do! writer.Notify(ServerFrame.Reply(id, HostReply.Quitting), cancellation)

                                            return!
                                                presentation.WaitUntil(
                                                    "terminal restored after shutdown reply",
                                                    restored,
                                                    cancellation,
                                                    timeout = TimeSpan.FromSeconds 5.
                                                )
                                        | other -> return failtestf "Expected host shutdown, got %O" other
                                    })
                        }

                    testCaseTask "unknown terminal background colors status fields while keeping native background"
                    <| fun () ->
                        task {
                            do!
                                withClientPreferences
                                    (Some ClientPreferences.defaults)
                                    (fun presentation _ _ _ _ cancellation ->
                                        task {
                                            let! frame =
                                                presentation.WaitForFrame(
                                                    "model appears in the horizon",
                                                    (fun frame ->
                                                        frame.ClippedBounds "composer:horizon"
                                                        |> Option.bind (fun bounds ->
                                                            frame.FindText("echo", within = bounds))
                                                        |> Option.map (fun _ -> frame)),
                                                    cancellation
                                                )

                                            let rows = frame.Screen.Split('\n')

                                            let row key =
                                                let y = (frame.Bounds key |> Option.get).Y
                                                rows[y], y

                                            let cellIn (line: string, y) (label: string) =
                                                let x = line.IndexOf(label, StringComparison.Ordinal)
                                                Expect.isTrue (x >= 0) (sprintf "row contains %s: %s" label line)
                                                frame.Cell(x, y) |> Option.get

                                            let footerLine, footerY = row "footer.supporting"
                                            let horizonLine, horizonY = row "composer:horizon"

                                            Expect.isNone (frame.Bounds "header.ribbon") "the top edge has no header"

                                            Expect.isFalse
                                                (horizonLine.Contains "New conversation")
                                                "the draft has no placeholder title"

                                            Expect.isFalse (horizonLine.Contains "Idle") "idle state is omitted"
                                            Expect.stringContains horizonLine "echo" "configured model remains visible"

                                            let directory = cellIn (footerLine, footerY) "auto"
                                            let model = cellIn (horizonLine, horizonY) "echo"
                                            let divider = cellIn (horizonLine, horizonY) "─"

                                            Expect.isTrue model.Foreground.HasValue "model uses an accent color"

                                            Expect.isTrue
                                                directory.Foreground.HasValue
                                                "permission mode uses the supporting row color"

                                            Expect.equal
                                                directory.Foreground
                                                model.Foreground
                                                "Auto permission mode uses the same accent as the model"

                                            Expect.isTrue
                                                divider.Foreground.HasValue
                                                "divider uses semantic hairline color instead of plain white"

                                            for line, y in [ horizonLine, horizonY ] do
                                                for x = 0 to line.Length - 1 do
                                                    Expect.isFalse
                                                        ((frame.Cell(x, y) |> Option.get).Attributes.HasFlag
                                                            TextAttributes.Bold)
                                                        "status fields use color without bold"

                                                    Expect.isFalse
                                                        ((frame.Cell(x, y) |> Option.get).Background.HasValue)
                                                        "native terminal background stays untouched"

                                            return ()
                                        })

                        }
                    testCaseTask "open Status updates on disconnection and offers Reconnect"
                    <| fun () ->
                        task {
                            do!
                                withClient (fun presentation _ _ peer _ cancellation ->
                                    task {
                                        presentation.Push("\u0010status\r")

                                        do!
                                            presentation.WaitUntil(
                                                "status connected",
                                                (fun () ->
                                                    presentation.Screen.Split('\n')
                                                    |> Array.exists (fun r ->
                                                        r.Contains "◇ Status" && r.Contains "connected")),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )

                                        peer.Disconnect()

                                        do!
                                            presentation.WaitUntil(
                                                "status offline",
                                                (fun () ->
                                                    presentation.Screen.Split('\n')
                                                    |> Array.exists (fun r ->
                                                        r.Contains "◇ Status" && r.Contains "offline")),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )

                                        let! scope = presentation.WaitForPanelScope(cancellation)
                                        do! presentation.WaitForBounds(scope.key "reconnect", cancellation) |> waitUnit

                                        Expect.isFalse
                                            (presentation.ScreenContains "Copy full status")
                                            "Status has no copy action"
                                    })
                        }
                    testCaseTask "model activity follows the reader and returning to the bottom focuses the draft"
                    <| fun () ->
                        withClient (fun presentation _ writer _ _ cancellation ->
                            task {
                                let session = "reader-focus"

                                do!
                                    writer.Notify(
                                        sessionNotice session "main" (Some "Reader focus") SessionRunState.Running,
                                        cancellation
                                    )

                                do! presentation.WaitFor("Waiting for model…", cancellation) |> waitUnit

                                let pulses () =
                                    presentation.Screen
                                    |> Seq.filter (fun glyph -> "⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏".Contains glyph)
                                    |> Seq.length

                                Expect.equal (pulses ()) 1 "waiting owns the only spinner"
                                let reasoning = [ 1..8 ] |> List.map (sprintf "trace-%d") |> String.concat "\n"

                                do!
                                    writer.Notify(
                                        ServerFrame.Event(HostEvent.Delta(session, None, true, reasoning)),
                                        cancellation
                                    )

                                do! presentation.WaitFor("trace-8", cancellation) |> waitUnit

                                Expect.isFalse
                                    (presentation.ScreenContains "Waiting for model…")
                                    "reasoning replaces the tip"

                                Expect.isFalse
                                    (presentation.ScreenContains "trace-5")
                                    "only the three latest trace rows remain"

                                Expect.equal (pulses ()) 1 "the active reasoning title owns the spinner"

                                let reply = String.concat "\n" [ for index in 1..70 -> sprintf "body-%02d" index ]

                                do!
                                    writer.Notify(
                                        ServerFrame.Event(HostEvent.Delta(session, None, false, reply)),
                                        cancellation
                                    )

                                do! presentation.WaitFor("body-70", cancellation) |> waitUnit
                                do! presentation.TabToMetric("conversation", cancellation)

                                let scrollBack () =
                                    task {
                                        presentation.Push("\u001b[5~")
                                        do! presentation.WaitFor("new lines · End", cancellation) |> waitUnit
                                        Expect.equal (pulses ()) 1 "history scrolling moves the spinner to the horizon"
                                    }

                                do! scrollBack ()
                                presentation.Push("\u001b[6~")
                                do! presentation.WaitForFocusedMetric(ComposerControl.Editor.key, cancellation)
                                do! presentation.WaitForAbsent("new lines · End", cancellation) |> waitUnit

                                do! presentation.TabToMetric("conversation", cancellation)
                                do! scrollBack ()
                                do! presentation.ClickText("new lines · End", cancellation)
                                do! presentation.WaitForFocusedMetric(ComposerControl.Editor.key, cancellation)
                                do! presentation.WaitForAbsent("new lines · End", cancellation) |> waitUnit

                                do! presentation.TabToMetric("conversation", cancellation)
                                do! scrollBack ()
                                presentation.Push("\u001b[F")
                                do! presentation.WaitForFocusedMetric(ComposerControl.Editor.key, cancellation)
                                presentation.Push("draft")
                                do! presentation.WaitForEditorCursor(5, cancellation)
                                presentation.Push("\u0001")
                                do! presentation.WaitForEditorCursor(0, cancellation)
                                presentation.Push("\u001b[F")
                                do! presentation.WaitForEditorCursor(5, cancellation)
                            })

                    testCaseTask "copy confirmations expire while the conversation is idle"
                    <| fun () ->
                        withClient (fun presentation _ writer _ copies cancellation ->
                            task {
                                let session = "copy-toast"

                                do!
                                    writer.Notify(
                                        sessionNotice session "main" (Some "Copy toast") SessionRunState.Idle,
                                        cancellation
                                    )

                                let reply =
                                    HistoryResponseFixtures.assistant session "reply" None 1L "copy from this turn" []

                                do! writer.Notify(ServerFrame.Event(HostEvent.Message reply), cancellation)
                                do! presentation.WaitFor("copy from this turn", cancellation) |> waitUnit

                                let copy () = presentation.Push("/copy\r")
                                copy ()
                                do! presentation.WaitFor("✓ Copied.", cancellation) |> waitUnit
                                do! presentation.WaitForAbsent("✓ Copied.", cancellation) |> waitUnit
                                Expect.equal (copies.ToArray()) [| "copy from this turn" |] "one clipboard effect"

                                copy ()
                                do! presentation.WaitFor("✓ Copied.", cancellation) |> waitUnit
                                presentation.Push("new draft")
                                do! presentation.WaitFor("new draft", cancellation) |> waitUnit

                                Expect.isFalse
                                    (presentation.ScreenContains "✓ Copied.")
                                    "typing clears only the prior confirmation"
                            })

                    testCaseTask "notice selection copies text and Escape restores the draft"
                    <| fun () ->
                        task {
                            do!
                                withClient (fun presentation reader writer _ copies cancellation ->
                                    task {
                                        presentation.Push("draft survives")

                                        do!
                                            presentation.WaitUntil(
                                                "draft entered",
                                                (fun () -> presentation.FocusedEditor = Some("draft survives", 14)),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )


                                        let original =
                                            "First line explains the problem.\n"
                                            + String.replicate 110 "detail "
                                            + "\nLast line is kept exactly: END-OF-NOTICE."

                                        do!
                                            writer.Notify(
                                                ServerFrame.Problem
                                                    {
                                                        owner = ProblemOwner.Host
                                                        code = ProblemCode.Refused
                                                        text = original
                                                    },
                                                cancellation
                                            )


                                        do!
                                            presentation.WaitFor("First line explains the problem.", cancellation)
                                            |> waitUnit

                                        do! presentation.ClickText("Details", cancellation)
                                        do! presentation.WaitFor("Hide notice", cancellation) |> waitUnit

                                        do!
                                            presentation.WaitFor("First line explains the problem.", cancellation)
                                            |> waitUnit

                                        Expect.isFalse
                                            (presentation.ScreenContains "Copy full notice")
                                            "notice has no copy button"

                                        let! scope = presentation.WaitForPanelScope(cancellation)
                                        let key = scope.key "reader-summary"
                                        let excerpt = "First line"

                                        let! column, row, ordinaryCell =
                                            presentation.WaitForFrame(
                                                "notice excerpt in the reader",
                                                (fun frame ->
                                                    frame.ClippedBounds key
                                                    |> Option.bind (fun bounds ->
                                                        frame.FindText(excerpt, within = bounds))
                                                    |> Option.map (fun (x, y) -> x, y, frame.Cell(x + 1, y))),
                                                cancellation
                                            )

                                        let x, y = column + 1, row + 1
                                        let finish = x + excerpt.Length - 1
                                        let selectionCell () = presentation.Cell(x, row)

                                        presentation.Push(
                                            sprintf
                                                "\u001b[<0;%d;%dM\u001b[<32;%d;%dM\u001b[<0;%d;%dm"
                                                x
                                                y
                                                finish
                                                y
                                                finish
                                                y
                                        )

                                        do!
                                            presentation.WaitUntil(
                                                "selected notice text copied",
                                                (fun () -> copies.Count = 1),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )

                                        Expect.equal
                                            (copies.ToArray())
                                            [| excerpt |]
                                            "selection copies the displayed text"

                                        do!
                                            presentation.WaitUntil(
                                                "notice selection rendered",
                                                (fun () -> selectionCell () <> ordinaryCell),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )

                                        presentation.Push("\u001b")

                                        do!
                                            presentation.WaitUntil(
                                                "Escape clears the notice selection",
                                                (fun () -> selectionCell () = ordinaryCell),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )

                                        presentation.Push("\u001b")

                                        do! presentation.WaitForAbsent("Hide notice", cancellation) |> waitUnit


                                        Expect.equal
                                            (presentation.FocusedNode |> Option.map _.MetricName)
                                            (Some "footer.details")
                                            "closing notice restores its invoking control"

                                        do! presentation.TabToMetric(ComposerControl.Editor.key, cancellation)

                                        Expect.equal
                                            presentation.FocusedEditor
                                            (Some("draft survives", 14))
                                            "dismissing notice details restores the draft"

                                        return! expectNoUserRequest reader writer cancellation
                                    })

                        }
                    testCaseTask "unavailable command in omni-palette explains why and Enter keeps the composer draft"
                    <| fun () ->
                        task {
                            do!
                                withClient (fun presentation reader writer _ _ cancellation ->
                                    task {
                                        presentation.Push("unsent draft")

                                        do!
                                            presentation.WaitUntil(
                                                "composer draft entered",
                                                (fun () -> presentation.FocusedEditor = Some("unsent draft", 12)),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )

                                        presentation.Push("\u0010copy")

                                        do!
                                            presentation.WaitFor("There is no completed reply to copy.", cancellation)
                                            |> waitUnit

                                        presentation.Push("\r")

                                        do!
                                            presentation.WaitFor("There is no completed reply to copy.", cancellation)
                                            |> waitUnit

                                        do!
                                            presentation.WaitUntil(
                                                "composer keeps unsent draft",
                                                (fun () -> presentation.FocusedEditor = Some("unsent draft", 12)),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )

                                        return! expectNoUserRequest reader writer cancellation
                                    })

                        }
                    testCaseTask "command suggestions omit duplicates and connected reconnect actions"
                    <| fun () ->
                        task {
                            do!
                                withClient (fun presentation reader writer _ _ cancellation ->
                                    task {
                                        presentation.Push("\u0010")

                                        do!
                                            presentation.WaitUntil(
                                                "omni-palette focused",
                                                (fun () -> presentation.FocusedRegion = Some "omni"),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )

                                        for query, expected, absent in
                                            [
                                                "", "❯ add-dir", "  Preferences"
                                                "", "  avatar", "❯ avatar"
                                                "", "  config", "  Connection setup"
                                                "settings", "❯ config", "❯ Settings"
                                                "quit agent", "❯ stop-host", "❯ Quit agent"
                                                "tools", "❯ tools", "/new"
                                                "status", "❯ status", "Connection and status"
                                                "notice", "❯ warnings", "Notice details"
                                                "reconnect", "No matching commands", "❯ Reconnect"
                                                "hide ui", "No matching commands", "❯ Hide UI"
                                                "display", "No matching commands", "❯ Display"
                                            ] do
                                            if query <> "" then
                                                presentation.Push(query)

                                                do!
                                                    presentation.WaitUntil(
                                                        "command query entered",
                                                        (fun () ->
                                                            presentation.FocusedEditor = Some(query, query.Length)),
                                                        cancellation,
                                                        timeout = TimeSpan.FromSeconds 5.
                                                    )

                                            do! presentation.WaitFor(expected, cancellation) |> waitUnit

                                            Expect.isFalse
                                                (presentation.Screen.Contains absent)
                                                ("duplicate or inactive action: " + absent)

                                            if query <> "" then
                                                presentation.Push("\u0001\u000b")

                                                do!
                                                    presentation.WaitUntil(
                                                        "query cleared",
                                                        (fun () -> presentation.FocusedEditor = Some("", 0)),
                                                        cancellation,
                                                        timeout = TimeSpan.FromSeconds 5.
                                                    )

                                        presentation.Push("\u001b")

                                        do!
                                            presentation.WaitUntil(
                                                "omni-palette closed",
                                                (fun () -> presentation.FocusedRegion = Some "composer"),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )


                                        return! expectNoUserRequest reader writer cancellation
                                    })

                        }
                    testCaseTask "clear starts a fresh conversation without ending the previous Session"
                    <| fun () ->
                        task {
                            do!
                                withClient (fun presentation reader writer _ _ cancellation ->
                                    task {
                                        do!
                                            writer.Notify(
                                                sessionNotice
                                                    "previous-session"
                                                    "main"
                                                    (Some "Previous task")
                                                    SessionRunState.Running,
                                                cancellation
                                            )


                                        do!
                                            writer.Notify(
                                                HistoryResponseFixtures.reply
                                                    "previous-session"
                                                    "previous-call"
                                                    1L
                                                    "Earlier answer",
                                                cancellation
                                            )

                                        do! presentation.WaitFor("Earlier answer", cancellation) |> waitUnit
                                        presentation.Push("\u0010new session\r")
                                        do! presentation.WaitForAbsent("Earlier answer", cancellation) |> waitUnit
                                        do! presentation.WaitForFocusedRegion("composer", cancellation) |> waitUnit


                                        Expect.isFalse
                                            (presentation.Screen.Contains "Earlier answer")
                                            "old transcript is no longer selected"

                                        do! expectNoUserRequest reader writer cancellation
                                        presentation.Push("next task\r")
                                        let! awaited106 = nextUserRequest reader writer cancellation

                                        match awaited106 with
                                        | Request.Message message ->
                                            Expect.equal message.text "next task" "the new conversation accepts input"

                                            return
                                                Expect.notEqual
                                                    (Message.selector message)
                                                    (Some "main")
                                                    "input targets a fresh selector"
                                        | request ->
                                            return
                                                failtestf "Expected a message in the new conversation, got %O" request
                                    })

                        }
                    testCaseTask "status and warnings remain available after disconnection"
                    <| fun () ->
                        task {
                            do!
                                withClient (fun presentation _ _ peer _ cancellation ->
                                    task {
                                        peer.Disconnect()
                                        do! presentation.WaitFor("Offline", cancellation) |> waitUnit
                                        presentation.Push("\u0010status\r")

                                        do!
                                            presentation.WaitUntil(
                                                "status offline",
                                                (fun () ->
                                                    presentation.Screen.Split('\n')
                                                    |> Array.exists (fun r ->
                                                        r.Contains "◇ Status" && r.Contains "offline")),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )

                                        do! presentation.WaitFor("◇ Status", cancellation) |> waitUnit
                                        presentation.Push("\u001b")

                                        do! presentation.WaitForFocusedRegion("composer", cancellation) |> waitUnit

                                        presentation.Push("\u0010warnings\r")
                                        do! presentation.WaitFor("Hide notice", cancellation) |> waitUnit

                                        return
                                            Expect.stringContains
                                                presentation.Screen
                                                "Connection dropped."
                                                "notice shows the connection failure"
                                    })

                        }
                    testCaseTask "compact executes directly on the current Session"
                    <| fun () ->
                        task {
                            do!
                                withClient (fun presentation reader writer _ _ cancellation ->
                                    task {
                                        for command in [ "compact" ] do
                                            presentation.Push("\u0010" + command)

                                            do!
                                                presentation.WaitUntil(
                                                    "omni command entered",
                                                    (fun () ->
                                                        presentation.FocusedRegion = Some "omni"
                                                        && presentation.FocusedEditor = Some(command, command.Length)),
                                                    cancellation,
                                                    timeout = TimeSpan.FromSeconds 5.
                                                )


                                            do!
                                                presentation.WaitFor(
                                                    "Send a message to start this chat.",
                                                    cancellation
                                                )
                                                |> waitUnit

                                            presentation.Push("\r")

                                            do!
                                                presentation.WaitFor(
                                                    "Send a message to start this chat.",
                                                    cancellation
                                                )
                                                |> waitUnit

                                            do!
                                                presentation.WaitUntil(
                                                    "composer restored empty",
                                                    (fun () ->
                                                        presentation.FocusedRegion = Some "composer"
                                                        && presentation.FocusedEditor = Some("", 0)),
                                                    cancellation,
                                                    timeout = TimeSpan.FromSeconds 5.
                                                )


                                        do!
                                            writer.Notify(
                                                sessionNotice
                                                    "created-session"
                                                    "main"
                                                    (Some "Created task")
                                                    SessionRunState.Idle,
                                                cancellation
                                            )

                                        do! presentation.WaitFor("Created task", cancellation) |> waitUnit
                                        presentation.Push("\u0010compact\r")
                                        let! awaited116 = nextUserRequest reader writer cancellation

                                        match awaited116 with
                                        | Request.Control(_, ControlRequest.Compact(target, None)) ->
                                            Expect.equal
                                                target
                                                "created-session"
                                                "compact targets the current Session directly"
                                        | other -> failtestf "Expected compact, got %O" other

                                        do! presentation.WaitForFocusedRegion("composer", cancellation) |> waitUnit
                                        return! expectNoUserRequest reader writer cancellation
                                    })

                        }
                    testCaseTask "a populated Profiles reply preserves initial list focus"
                    <| fun () ->
                        withClient (fun presentation reader writer _ _ cancellation ->
                            task {
                                presentation.Push "/profiles\r"
                                let! requested = nextUserRequest reader writer cancellation

                                let id =
                                    match requested with
                                    | Request.Profile(id, ProfileRequest.List) -> id
                                    | other -> failtestf "Expected profile list, got %O" other

                                do! presentation.WaitForFocusedMetric("profiles:list", cancellation)

                                do!
                                    writer.Notify(
                                        ServerFrame.Reply(id, HostReply.Profile(ProfileReply.Listed [ "reviewer" ])),
                                        cancellation
                                    )

                                do! presentation.WaitFor("reviewer", cancellation)
                                do! presentation.WaitForFocusedMetric("profiles:list", cancellation)

                                Expect.equal
                                    presentation.FocusedListItem
                                    (Some "reviewer")
                                    "the loaded profile is selected"
                            })

                    testCaseTask "an empty Profiles reply preserves list focus and n opens New profile"
                    <| fun () ->
                        withClient (fun presentation reader writer _ _ cancellation ->
                            task {
                                presentation.Push "/profiles\r"
                                let! requested = nextUserRequest reader writer cancellation

                                let id =
                                    match requested with
                                    | Request.Profile(id, ProfileRequest.List) -> id
                                    | other -> failtestf "Expected profile list, got %O" other

                                do! presentation.WaitForFocusedMetric("profiles:list", cancellation)

                                do!
                                    writer.Notify(
                                        ServerFrame.Reply(id, HostReply.Profile(ProfileReply.Listed [])),
                                        cancellation
                                    )

                                do! presentation.WaitFor("No profiles saved yet.", cancellation)
                                do! presentation.WaitForFocusedMetric("profiles:list", cancellation)
                                presentation.Push "n"

                                do!
                                    presentation.WaitForFocusedMetric(
                                        "profile-detail:entry:detail:profile:name",
                                        cancellation
                                    )
                            })

                    testCaseTask "empty MCP collection offers an add form"
                    <| fun () ->
                        withClient (fun presentation reader writer _ _ cancellation ->
                            task {
                                presentation.Push "/config\r"
                                let! requested = reader.ReadRequest(cancellation)

                                match requested with
                                | SettingsRequest(id, _) ->
                                    do!
                                        writer.Notify(
                                            ServerFrame.Reply(id, HostReply.Settings(SettingsFixtures.defaults)),
                                            cancellation
                                        )
                                | other -> failtestf "Expected Config query, got %O" other

                                do! presentation.WaitFor("openai / echo", cancellation)

                                do! presentation.WaitForFocusedMetric("settings:list:settings-fields", cancellation)

                                presentation.Push "/MCP mounts\u001b[B\r"
                                do! presentation.WaitForFocusedMetric("settings-detail:list", cancellation)
                                do! presentation.WaitFor("+ Add MCP mount", cancellation)
                                presentation.Push "\r"

                                do!
                                    presentation.WaitForFocusedMetric(
                                        "settings-detail:entry:detail:mount:prefix",
                                        cancellation
                                    )
                            })

                    testCaseTask "moving a hook restores the reordered row in Lifecycle hooks"
                    <| fun () ->
                        withClient (fun presentation reader writer _ _ cancellation ->
                            task {
                                let hook name =
                                    {
                                        command = name
                                        matcher = None
                                        timeout_ms = None
                                    }

                                let hooks =
                                    { ConfigForms.emptyHooks with
                                        stop = Some [ hook "first-hook"; hook "middle-hook"; hook "last-hook" ]
                                    }

                                let defaults = SettingsFixtures.defaults

                                let settings =
                                    { defaults with
                                        config =
                                            { defaults.config with
                                                hooks = Some hooks
                                            }
                                    }

                                presentation.Push "/config\r"
                                let! requested = reader.ReadRequest(cancellation)

                                match requested with
                                | SettingsRequest(id, _) ->
                                    do!
                                        writer.Notify(
                                            ServerFrame.Reply(id, HostReply.Settings(settings)),
                                            cancellation
                                        )
                                | other -> failtestf "Expected Config query, got %O" other

                                do! presentation.WaitFor("openai / echo", cancellation)

                                do! presentation.WaitForFocusedMetric("settings:list:settings-fields", cancellation)

                                presentation.Push "/Lifecycle hooks\u001b[B\r"
                                do! presentation.WaitForFocusedMetric("settings-detail:list", cancellation)
                                presentation.Push "\u001b[B\u001b[B\u001b[B\r"

                                do!
                                    presentation.WaitForFocusedMetric(
                                        "settings-detail:entry:detail:hook:command",
                                        cancellation
                                    )

                                do! presentation.TabToMetric("settings-detail:button:detail:down", cancellation)
                                presentation.Push "\r"
                                let! requested = nextUserRequest reader writer cancellation

                                let id = Request.id requested

                                let moved =
                                    { hooks with
                                        stop = Some [ hook "first-hook"; hook "last-hook"; hook "middle-hook" ]
                                    }

                                Expect.equal
                                    requested
                                    (Request.Settings(
                                        id,
                                        SettingsRequest.Update(
                                            settings.version,
                                            [ ConfigurationSection.Hooks(Some moved) ]
                                        )
                                    ))
                                    "the move places the selected hook last"

                                let updated =
                                    { settings with
                                        config =
                                            { settings.config with
                                                hooks = Some moved
                                            }
                                        version = "moved"
                                    }

                                do! writer.Notify(ServerFrame.Reply(id, HostReply.Settings(updated)), cancellation)
                                do! presentation.WaitForFocusedMetric("settings-detail:list", cancellation)

                                Expect.stringStarts
                                    (presentation.FocusedListItem |> Option.defaultValue "")
                                    "middle-hook"
                                    "selection follows the moved hook"

                                presentation.Push "\r"

                                do!
                                    presentation.WaitForFocusedMetric(
                                        "settings-detail:entry:detail:hook:command",
                                        cancellation
                                    )
                            })

                    testCaseTask "session deletion remains cancellable after filtering out all rows"
                    <| fun () ->
                        withClient (fun presentation reader writer _ _ cancellation ->
                            task {
                                presentation.Push "/resume\r"
                                let! requested = nextUserRequest reader writer cancellation

                                let session =
                                    { QueryResponseFixtures.snapshot "archive" with
                                        state = SessionRunState.Closed
                                        title = Some "Archived session"
                                    }

                                let entry =
                                    {
                                        snapshot = session |> SessionSummary.ofDetail
                                        activity = ""
                                        priority = 0L
                                        last_activity = 0L
                                    }

                                match requested with
                                | Request.Sessions(id, _) ->
                                    do!
                                        writer.Notify(
                                            ServerFrame.Reply(
                                                id,
                                                HostReply.Sessions(SessionPage.create [ entry ] None)
                                            ),
                                            cancellation
                                        )
                                | other -> failtestf "Expected Sessions query, got %O" other

                                do! presentation.WaitFor("Archived session", cancellation)
                                do! presentation.WaitForFocusedMetric("hub:list", cancellation)
                                presentation.Push "d"

                                do! presentation.WaitForFocusedMetric("hub:button:detail:cancel-delete", cancellation)

                                do! presentation.TabToMetric("hub:list", cancellation)
                                presentation.Push "/"
                                do! presentation.WaitForFocusedMetric("hub:entry:hub-query", cancellation)
                                presentation.Push "no matching sessions"
                                do! presentation.WaitForEditorCursor("no matching sessions".Length, cancellation)

                                do! presentation.TabToMetric("hub:button:detail:cancel-delete", cancellation)
                                presentation.Push "\r"
                                do! presentation.WaitForNoBounds("hub:button:detail:confirm-delete", cancellation)

                                Expect.isFalse
                                    (presentation.ScreenContains "Permanently delete")
                                    "the filtered confirmation was cancelled"
                            })

                    testCaseTask
                        "approval digits confirm only on the choice list while ordinary questions support Down+Enter"
                    <| fun () ->
                        task {
                            do!
                                withClient (fun presentation reader writer _ _ cancellation ->
                                    task {
                                        let baseSession =
                                            { QueryResponseFixtures.snapshot "sess-gate" with
                                                selector = "main"
                                                title = Some "Gate check"
                                                state = SessionRunState.Waiting
                                                binding.model = "echo"
                                                binding.reasoning_effort = Some "high"
                                                question =
                                                    Some
                                                        {
                                                            id = "a1/call-approve"
                                                            kind = QuestionKind.Approval
                                                            text = "Execute external command?"
                                                            options = [ "Deny"; "Approve once" ]
                                                        }
                                                workspace =
                                                    WorkspaceSnapshot.Dir(
                                                        Path.GetTempPath(),
                                                        WorkspaceAccess.ReadWrite
                                                    )
                                                head = Some "a1"
                                                context.window_tokens = 10000L
                                            }

                                        // The waiting task of the model's call is the approval the question asks for.
                                        do!
                                            writer.Notify(
                                                ServerFrame.Event(
                                                    HostEvent.Message(
                                                        HistoryResponseFixtures.assistant
                                                            "sess-gate"
                                                            "a1"
                                                            None
                                                            1L
                                                            ""
                                                            [
                                                                HistoryResponseFixtures.call
                                                                    "call-approve"
                                                                    "shell"
                                                                    "{}"
                                                            ]
                                                    )
                                                ),
                                                cancellation
                                            )

                                        do!
                                            writer.Notify(
                                                ServerFrame.Event(
                                                    HostEvent.Task(
                                                        HistoryResponseFixtures.task
                                                            "sess-gate"
                                                            "t1"
                                                            "call-approve"
                                                            "shell"
                                                            TaskRunState.Waiting
                                                    )
                                                ),
                                                cancellation
                                            )

                                        do!
                                            writer.Notify(
                                                ServerFrame.Event(HostEvent.Session baseSession),
                                                cancellation
                                            )

                                        do! presentation.WaitFor("Approval required", cancellation) |> waitUnit
                                        presentation.Push("\u001b")
                                        do! presentation.WaitForFocusedRegion("composer", cancellation)
                                        presentation.Push("/Answer question\r")

                                        do! presentation.WaitFor("Approval required", cancellation) |> waitUnit
                                        do! presentation.WaitForFocusedMetric("question:list", cancellation)

                                        do!
                                            presentation.TabToMetric(
                                                "question:entry:answer:a1/call-approve",
                                                cancellation
                                            )

                                        presentation.Push "2"
                                        do! presentation.WaitForEditorCursor(1, cancellation)
                                        do! expectNoUserRequest reader writer cancellation
                                        do! presentation.TabToMetric("question:list", cancellation)
                                        presentation.Push "2"
                                        let! approvedReq = nextUserRequest reader writer cancellation

                                        match approvedReq with
                                        | Request.Answer(reqId, "sess-gate", "a1/call-approve", "Approve once") ->
                                            do!
                                                writer.Notify(
                                                    ServerFrame.Reply(
                                                        reqId,
                                                        HostReply.Accepted(
                                                            AdmissionKind.Answer,
                                                            "sess-gate",
                                                            "a1/call-approve",
                                                            1L
                                                        )
                                                    ),
                                                    cancellation
                                                )
                                        | other -> failtestf "Expected Approve once answer request, got %O" other

                                        // Ordinary structured question supports Down + Enter choice without Alt chords.
                                        let ordinarySession =
                                            { baseSession with
                                                question =
                                                    Some
                                                        {
                                                            id = "q-ordinary"
                                                            kind = QuestionKind.Prompt
                                                            text = "Pick target?"
                                                            options = [ "Alpha"; "Beta" ]
                                                        }
                                            }

                                        do!
                                            writer.Notify(
                                                ServerFrame.Event(HostEvent.Session ordinarySession),
                                                cancellation
                                            )

                                        do!
                                            presentation.WaitUntil(
                                                "ordinary question or Next question button shown",
                                                (fun () ->
                                                    presentation.Screen.Contains(
                                                        "Pick target?",
                                                        StringComparison.Ordinal
                                                    )
                                                    || presentation.Screen.Contains(
                                                        "Next question",
                                                        StringComparison.Ordinal
                                                    )),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )

                                        if
                                            not (
                                                presentation.Screen.Contains("Pick target?", StringComparison.Ordinal)
                                            )
                                        then
                                            do! presentation.ClickText("Next question", cancellation)

                                        do! presentation.WaitFor("Pick target?", cancellation) |> waitUnit
                                        do! presentation.WaitForFocusedMetric("question:list", cancellation)

                                        presentation.Push("\u001b[B\r")

                                        let mutable ordinaryReq = None

                                        while ordinaryReq.IsNone do
                                            let! req = nextUserRequest reader writer cancellation

                                            match req with
                                            | Request.Sessions(sid, _) ->
                                                do!
                                                    writer.NotifyQuery(
                                                        "sessions",
                                                        sid,
                                                        """{"entries":[]}""",
                                                        cancellation
                                                    )
                                            | other -> ordinaryReq <- Some other

                                        match ordinaryReq.Value with
                                        | Request.Answer(_, "sess-gate", "q-ordinary", "Beta") -> ()
                                        | other -> failtestf "Expected Beta answer from Down+Enter, got %O" other
                                    })
                        }
                    testCaseTask "slash stays isolated while omni switches Sessions and panels"
                    <| fun () ->
                        task {
                            do!
                                withClient (fun presentation reader writer _ _ cancellation ->
                                    task {
                                        let rootSession =
                                            { QueryResponseFixtures.snapshot "sess-root" with
                                                selector = "main"
                                                title = Some "Root session"
                                                state = SessionRunState.Running
                                                stepping = true
                                                binding.provider = Some "openai"
                                                binding.model = "gpt-5.5"
                                                binding.reasoning_effort = Some "high"
                                                workspace =
                                                    WorkspaceSnapshot.Dir(
                                                        Path.GetTempPath(),
                                                        WorkspaceAccess.ReadWrite
                                                    )
                                                context.estimated_tokens = Some 5000L
                                                context.window_tokens = 10000L
                                            }

                                        let childSession =
                                            { rootSession with
                                                session = "sess-child"
                                                selector = "child-1"
                                                title = Some "Verifier worker"
                                                parent = Some "sess-root"
                                            }

                                        do!
                                            writer.Notify(
                                                ServerFrame.Event(HostEvent.Session rootSession),
                                                cancellation
                                            )

                                        do!
                                            writer.Notify(
                                                ServerFrame.Event(HostEvent.Session childSession),
                                                cancellation
                                            )

                                        do! presentation.WaitFor("Root session", cancellation) |> waitUnit
                                        do! presentation.WaitFor("subagent", cancellation) |> waitUnit

                                        presentation.Push("/")

                                        let! frame, tray =
                                            presentation.WaitForFrame(
                                                "populated slash completion tray",
                                                (fun frame ->
                                                    frame.Bounds "slash.tray"
                                                    |> Option.filter (fun _ ->
                                                        frame.ScreenContains "/clear"
                                                        && frame.ScreenContains "/config")
                                                    |> Option.map (fun tray -> frame, tray)),
                                                cancellation
                                            )

                                        Expect.equal tray.X 0 "slash completion is flush left"
                                        Expect.isLessThanOrEqual tray.Height 8 "slash browsing is bounded"
                                        let rows = frame.Screen.Split('\n')
                                        let clear = rows |> Array.find (fun line -> line.Contains "/clear")
                                        let config = rows |> Array.find (fun line -> line.Contains "/config")

                                        Expect.stringContains
                                            clear
                                            "Start a new chat"
                                            "description shares the command row"

                                        Expect.stringContains
                                            config
                                            "Edit settings"
                                            "second row also has a description"

                                        Expect.equal
                                            (clear.IndexOf("Start a new chat", StringComparison.Ordinal))
                                            (config.IndexOf("Edit settings", StringComparison.Ordinal))
                                            "the two description columns align"

                                        Expect.isNone (frame.Bounds "omni:card") "slash does not borrow the omni modal"

                                        Expect.isFalse
                                            (clear.Contains "Session" || config.Contains "Command")
                                            "category badges stay out of slash completion"

                                        Expect.equal frame.FocusedRegion (Some "composer") "composer retains focus"
                                        presentation.Push("\u001b")

                                        do!
                                            presentation.WaitUntil(
                                                "slash dismissed",
                                                (fun () -> presentation.FocusedEditor = Some("", 0)),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )

                                        presentation.Push("\u0010Verifier")
                                        do! presentation.WaitFor("❯ Verifier worker", cancellation) |> waitUnit

                                        Expect.isFalse
                                            (presentation.ScreenContains "Session: Verifier worker")
                                            "the session title has no category prefix"

                                        presentation.Push("\r")

                                        do!
                                            presentation.WaitUntil(
                                                "child Session opened",
                                                (fun () ->
                                                    presentation.FocusedRegion = Some "composer"
                                                    && (presentation.Bounds OmniControl.Card.key).IsNone),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )

                                        presentation.Push("\u0010Root\r")

                                        do!
                                            presentation.WaitForFrame(
                                                "returned to root session",
                                                (fun frame ->
                                                    frame.ClippedBounds "composer:horizon"
                                                    |> Option.bind (fun bounds ->
                                                        frame.FindText("Root session", within = bounds))
                                                    |> Option.map ignore),
                                                cancellation
                                            )

                                        presentation.Push("/settings")
                                        do! presentation.WaitFor("❯ /config", cancellation) |> waitUnit
                                        presentation.Push("\t")
                                        do! presentation.WaitForEditorCursor(7, cancellation)

                                        Expect.equal
                                            presentation.FocusedEditor
                                            (Some("/config", 7))
                                            "Tab completes the alias in place"

                                        presentation.Push("\t")

                                        do!
                                            presentation.WaitForFocusedMetric(
                                                "settings:list:settings-fields",
                                                cancellation
                                            )

                                        presentation.Push("/effort")

                                        do!
                                            presentation.WaitUntil(
                                                "Config filters inline",
                                                (fun () ->
                                                    presentation.ScreenContains "Reasoning effort"
                                                    && not (presentation.ScreenContains "Working directory")),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )

                                        presentation.Push("\u001b")

                                        do!
                                            presentation.WaitForFocusedMetric(
                                                "settings:list:settings-fields",
                                                cancellation
                                            )

                                        do!
                                            presentation.WaitUntil(
                                                "Escape restores Config rows",
                                                (fun () -> presentation.ScreenContains "Working directory"),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )

                                        Expect.isFalse
                                            (presentation.ScreenContains "Save defaults"
                                             || presentation.ScreenContains "Discard default edits")
                                            "no redundant actions"

                                        presentation.Push("\u001b[B\u001b[C")

                                        let! requested = nextUserRequest reader writer cancellation

                                        match requested with
                                        | Request.Control(_, ControlRequest.Bind("sess-root", change)) ->
                                            Expect.equal
                                                change.reasoning_effort
                                                (Galatea.Protocol.Change.Set "xhigh")
                                                "Right selects the next supported tier"
                                        | other -> failtestf "Expected reasoning effort binding, got %O" other

                                        let bindingId = Request.id requested

                                        do!
                                            writer.Notify(
                                                ServerFrame.Reply(
                                                    bindingId,
                                                    HostReply.Accepted(
                                                        AdmissionKind.Control,
                                                        rootSession.session,
                                                        "control-" + bindingId,
                                                        0L
                                                    )
                                                ),
                                                cancellation
                                            )

                                        let! saved = nextUserRequest reader writer cancellation

                                        match saved with
                                        | Request.Settings(id,
                                                           SettingsRequest.Update(_,
                                                                                  [ ConfigurationSection.Model(Some model) ])) ->
                                            Expect.equal
                                                model.model
                                                rootSession.binding.model
                                                "save uses the active model"

                                            Expect.equal
                                                model.reasoning_effort
                                                (Some "xhigh")
                                                "the next chat uses the selected tier"

                                            let defaults = SettingsFixtures.defaults

                                            let updated =
                                                { defaults with
                                                    version = "v2"
                                                    config =
                                                        { defaults.config with
                                                            model = Some model
                                                        }
                                                }

                                            do!
                                                writer.Notify(
                                                    ServerFrame.Reply(id, HostReply.Settings(updated)),
                                                    cancellation
                                                )
                                        | other -> failtestf "Expected a model default update, got %O" other

                                        do!
                                            writer.Notify(
                                                ServerFrame.Event(
                                                    HostEvent.Session
                                                        { rootSession with
                                                            binding =
                                                                { rootSession.binding with
                                                                    reasoning_effort = Some "xhigh"
                                                                }
                                                        }
                                                ),
                                                cancellation
                                            )

                                        do!
                                            presentation.WaitUntil(
                                                "updated effort in Config",
                                                (fun () ->
                                                    presentation.Screen.Split('\n')
                                                    |> Array.exists (fun row ->
                                                        row.Contains "Reasoning effort" && row.Contains "xhigh")),
                                                cancellation,
                                                timeout = TimeSpan.FromSeconds 5.
                                            )

                                        presentation.Push("\u001b[A\r")

                                        do! presentation.WaitFor("Select model", cancellation)

                                        do! presentation.WaitForFocusedMetric("model-picker:list", cancellation)

                                        presentation.Push("\u0003")

                                        do!
                                            presentation.WaitForFocusedMetric(
                                                "settings:list:settings-fields",
                                                cancellation
                                            )

                                        Expect.equal
                                            presentation.FocusedRegion
                                            (Some "panel")
                                            "Ctrl+C stepped back 1 level to Config"

                                        presentation.Push("/Allowed tools\u001b[B\r")
                                        do! presentation.WaitForFocusedMetric("tools:list:capabilities", cancellation)
                                        presentation.Push "/"

                                        do!
                                            presentation.WaitForFocusedMetric(
                                                "tools:entry:capability-query",
                                                cancellation
                                            )

                                        Expect.isFalse
                                            (presentation.Bounds "settings:entry:settings-filter").IsSome
                                            "Tools opens as a sub-panel"

                                        presentation.Push("read")
                                        do! presentation.WaitForEditorCursor(4, cancellation)
                                        presentation.Push("\u001b")
                                        do! presentation.WaitForFocusedMetric("tools:list:capabilities", cancellation)

                                        Expect.equal
                                            presentation.FocusedRegion
                                            (Some "panel")
                                            "Escape first clears tool search"

                                        presentation.Push("\u001b")

                                        do!
                                            presentation.WaitForFocusedMetric(
                                                "settings:list:settings-fields",
                                                cancellation
                                            )

                                        Expect.stringStarts
                                            (presentation.FocusedListItem |> Option.defaultValue "")
                                            "Allowed tools"
                                            "Escape returns to the originating Config row"

                                        presentation.Push "\u001b"
                                        do! presentation.WaitForAbsent("[Esc Clear filter]", cancellation)
                                        do! presentation.WaitFor("Working directory", cancellation)
                                        presentation.Push "\u001b"
                                        do! presentation.WaitForFocusedRegion("composer", cancellation)

                                        for command, title, legacyKey in
                                            [
                                                "/status", "◇ Status", None
                                                "/context", "◇ Context", None
                                                "/config", "◇ Config", Some "settings:list:settings-fields"
                                            ] do
                                            presentation.Push(command + "\r")
                                            do! presentation.WaitFor(title, cancellation)

                                            let! key =
                                                task {
                                                    match legacyKey with
                                                    | Some key -> return key
                                                    | None ->
                                                        let! scope = presentation.WaitForPanelScope(cancellation)
                                                        return scope.key "scroll"
                                                }

                                            do! presentation.WaitForFocusedMetric(key, cancellation)

                                            if command <> "/config" then
                                                presentation.Push "\u001b[1;3D\u001b[1;3C"
                                                do! presentation.WaitForFocusedMetric(key, cancellation)

                                            presentation.Push "\u0003"
                                            do! presentation.WaitForFocusedRegion("composer", cancellation)
                                            do! presentation.WaitForNoBounds(key, cancellation)

                                    })
                        }
                    testCaseTask "rewind scrubs a tall transcript with keys and clicks and cancels back to live follow"
                    <| fun () ->
                        withClient (fun presentation reader writer _ _ cancellation ->
                            task {
                                let session =
                                    match sessionNotice "scrub" "main" (Some "Scrub check") SessionRunState.Idle with
                                    | ServerFrame.Event(HostEvent.Session snapshot) ->
                                        ServerFrame.Event(HostEvent.Session { snapshot with head = Some "a8" })
                                    | other -> failtestf "Expected Session fixture, got %O" other

                                do! writer.Notify(session, cancellation)

                                let! initialRead = reader.ReadRequest(cancellation)

                                let messages =
                                    [
                                        for index in 2L .. 8L do
                                            let input = sprintf "u%d" index
                                            let parent = Some(sprintf "a%d" (index - 1L))

                                            yield
                                                HistoryResponseFixtures.user
                                                    "scrub"
                                                    input
                                                    parent
                                                    (index * 2L)
                                                    (sprintf "Scrub prompt %02d" index)

                                            yield
                                                HistoryResponseFixtures.assistant
                                                    "scrub"
                                                    (sprintf "a%d" index)
                                                    (Some input)
                                                    (index * 2L + 1L)
                                                    (sprintf "Scrub answer %02d\nsecond line\nthird line" index)
                                                    []
                                    ]

                                match initialRead with
                                | HistoryRequest(id, _) ->
                                    do!
                                        writer.Notify(
                                            ServerFrame.Reply(
                                                id,
                                                HostReply.History(
                                                    writer.HistorySession id,
                                                    HistoryResponseFixtures.page messages [] (Some "older")
                                                )
                                            ),
                                            cancellation
                                        )
                                | other -> failtestf "Expected history, got %O" other

                                let! full =
                                    presentation.WaitForFrame(
                                        "undocked conversation with the latest answer",
                                        (fun frame ->
                                            frame.Bounds "conversation"
                                            |> Option.filter (fun _ -> frame.ScreenContains "Scrub answer 08")),
                                        cancellation
                                    )

                                presentation.Push "/rewind\r"
                                let! scope = presentation.WaitForPanelScope(cancellation)
                                let prompts = scope.key "prompts"
                                do! presentation.WaitForFocusedMetric(prompts, cancellation)

                                let! docked =
                                    presentation.WaitForFrame(
                                        "the committed docked conversation bounds",
                                        (fun frame ->
                                            frame.Bounds "conversation"
                                            |> Option.filter (fun bounds -> bounds.Height < full.Height)),
                                        cancellation
                                    )

                                Expect.isLessThan
                                    docked.Height
                                    full.Height
                                    "opening the dock shrinks the real conversation canvas"

                                let promptVisible label =
                                    presentation.WaitForFrame(
                                        label + " visible above the dock",
                                        (fun frame ->
                                            frame.ClippedBounds "conversation"
                                            |> Option.bind (fun bounds -> frame.FindText(label, within = bounds))
                                            |> Option.map ignore),
                                        cancellation
                                    )

                                do! promptVisible "Scrub prompt 08"
                                presentation.Push "\u001b[A"
                                do! presentation.WaitFor("1 subsequent turn", cancellation)
                                do! promptVisible "Scrub prompt 07"
                                presentation.Push "\u001b[B"
                                do! presentation.WaitFor("0 subsequent turns", cancellation)
                                do! promptVisible "Scrub prompt 08"
                                let! olderRead = reader.ReadRequest(cancellation)

                                match olderRead with
                                | HistoryRequest(id, body) ->
                                    Expect.equal
                                        (TestJson.fieldText
                                            "cursor"
                                            (body.GetProperty("view").GetProperty("conversation_query")))
                                        "older"
                                        "opening Rewind reads the preceding page"

                                    let older = HistoryResponseFixtures.user "scrub" "u1" None 1L "Scrub oldest prompt"

                                    do!
                                        writer.Notify(
                                            ServerFrame.Reply(
                                                id,
                                                HostReply.History(
                                                    writer.HistorySession id,
                                                    HistoryResponseFixtures.page [ older ] [] None
                                                )
                                            ),
                                            cancellation
                                        )
                                | other -> failtestf "Expected automatic Rewind history, got %O" other

                                do! presentation.WaitFor("Scrub oldest prompt", cancellation)
                                do! promptVisible "Scrub prompt 08"

                                for _ in 1..7 do
                                    presentation.Push "\u001b[A"

                                do! presentation.WaitFor("7 subsequent turns", cancellation)
                                do! promptVisible "Scrub oldest prompt"
                                presentation.Push "\u001b"
                                do! presentation.WaitForNoBounds(prompts, cancellation)
                                do! presentation.WaitFor("Scrub answer 08", cancellation)
                                presentation.Push "\u001b"
                                do! presentation.WaitFor("Esc Esc rewind", cancellation)
                                presentation.Push "\u001b"
                                let! reopened = presentation.WaitForPanelScope(cancellation)
                                let prompts = reopened.key "prompts"
                                do! presentation.WaitForFocusedMetric(prompts, cancellation)
                                do! promptVisible "Scrub prompt 08"

                                do!
                                    presentation.ClickFrame(
                                        "visible rewind prompt 07",
                                        (fun frame ->
                                            frame.ClippedBounds prompts
                                            |> Option.bind (fun bounds ->
                                                frame.FindText("Scrub prompt 07", within = bounds)
                                                |> Option.map (fun (_, row) -> bounds.X + 1, row))),
                                        cancellation
                                    )

                                let! draftRead = reader.ReadRequest(cancellation)

                                match draftRead with
                                | Request.ReadHistory(_,
                                                      {
                                                          view = HistoryReadView.InputDraft draft
                                                      }) ->
                                    Expect.equal draft.value "u7" "click selects and prepares the clicked prompt"
                                | other -> failtestf "Expected clicked prompt draft, got %O" other

                                do! promptVisible "Scrub prompt 07"
                                presentation.Push "\u001b"
                                do! presentation.WaitForNoBounds(prompts, cancellation)
                                do! presentation.WaitFor("Scrub answer 08", cancellation)
                            })
                    testCaseTask "in-place rewind keeps timeline visible and can fork before the selected prompt"
                    <| fun () ->
                        task {
                            do!
                                withClient (fun presentation reader writer _ _ cancellation ->
                                    task {
                                        let session =
                                            { QueryResponseFixtures.snapshot "sess-rewind" with
                                                selector = "main"
                                                title = Some "Rewind check"
                                                binding.model = "echo"
                                                binding.reasoning_effort = Some "high"
                                                workspace =
                                                    WorkspaceSnapshot.Dir(
                                                        Path.GetTempPath(),
                                                        WorkspaceAccess.ReadWrite
                                                    )
                                                head = Some "rec-4"
                                                context.window_tokens = 10000L
                                            }

                                        let historyPage =
                                            HistoryReply.Conversation
                                                {
                                                    snapshot = Some 4L
                                                    messages =
                                                        [
                                                            HistoryResponseFixtures.user
                                                                "sess-rewind"
                                                                "rec-3"
                                                                (Some "rec-2")
                                                                3L
                                                                "latest prompt"
                                                            HistoryResponseFixtures.assistant
                                                                "sess-rewind"
                                                                "rec-4"
                                                                (Some "rec-3")
                                                                4L
                                                                "latest answer"
                                                                []
                                                        ]
                                                    tasks = []
                                                    cursor = Some "older-page"
                                                }

                                        let olderPage =
                                            HistoryReply.Conversation
                                                {
                                                    snapshot = Some 4L
                                                    messages =
                                                        [
                                                            HistoryResponseFixtures.user
                                                                "sess-rewind"
                                                                "rec-1"
                                                                None
                                                                1L
                                                                "first prompt"
                                                            HistoryResponseFixtures.assistant
                                                                "sess-rewind"
                                                                "rec-2"
                                                                (Some "rec-1")
                                                                2L
                                                                "first answer"
                                                                []
                                                        ]
                                                    tasks = []
                                                    cursor = None
                                                }

                                        do! writer.Notify(ServerFrame.Event(HostEvent.Session session), cancellation)
                                        let! histReq = reader.ReadRequest(cancellation)

                                        match histReq with
                                        | HistoryRequest(id, _) ->
                                            do!
                                                writer.Notify(
                                                    ServerFrame.Reply(
                                                        id,
                                                        HostReply.History("sess-rewind", historyPage)
                                                    ),
                                                    cancellation
                                                )
                                        | other -> failtestf "Expected initial history read, got %O" other

                                        do! presentation.WaitFor("latest answer", cancellation) |> waitUnit
                                        presentation.Push("/Edit previous prompt\r")

                                        do! presentation.WaitFor("0 subsequent turns", cancellation) |> waitUnit

                                        let! scope = presentation.WaitForPanelScope(cancellation)
                                        do! presentation.WaitForFocusedMetric(scope.key "prompts", cancellation)

                                        Expect.isTrue
                                            (presentation.ScreenContains "latest answer")
                                            "in-place Rewind keeps conversation timeline visible"

                                        Expect.stringContains
                                            (presentation.FocusedListItem |> Option.defaultValue "")
                                            "latest prompt"
                                            "latest prompt starts selected"

                                        let! older = reader.ReadRequest(cancellation)

                                        match older with
                                        | HistoryRequest(id, body) ->
                                            Expect.equal
                                                (TestJson.fieldText
                                                    "cursor"
                                                    (body.GetProperty("view").GetProperty("conversation_query")))
                                                "older-page"
                                                "opening Rewind reads the preceding history page"

                                            do!
                                                writer.Notify(
                                                    ServerFrame.Reply(id, HostReply.History("sess-rewind", olderPage)),
                                                    cancellation
                                                )
                                        | other -> failtestf "Expected earlier history, got %O" other

                                        do! presentation.WaitFor("first prompt", cancellation) |> waitUnit

                                        Expect.stringContains
                                            (presentation.FocusedListItem |> Option.defaultValue "")
                                            "latest prompt"
                                            "selection keeps its record ID after prepending"

                                        presentation.Push "\u001b[A"
                                        do! presentation.WaitFor("1 subsequent turn", cancellation) |> waitUnit
                                        presentation.Push "f"
                                        let! forkReq = reader.ReadRequest(cancellation)

                                        match forkReq with
                                        | Request.Control(_, ControlRequest.Fork("sess-rewind", _, Some "rec-1")) -> ()
                                        | other -> failtestf "Expected Fork before rec-1, got %O" other
                                    })
                        }
                ]
            testList
                "unit"
                [
                    testCase "an exact command outranks an action whose description contains the query"
                    <| fun _ ->
                        let choice name description =
                            {
                                name = name
                                description = description
                                disabledReason = None
                                action = name
                            }

                        let completion =
                            CommandCompletion.ofQuery
                                "copy"
                                [
                                    choice "notice details" "Read or copy the complete notice"
                                    choice "copy" "Copy the latest reply"
                                ]

                        Expect.equal
                            (CommandCompletion.selected completion |> Option.map _.name)
                            (Some "copy")
                            "Enter selects exact copy"
                    testCase "link parsing keeps paths and line numbers, accepts web URLs, rejects other schemes"
                    <| fun _ ->
                        Expect.equal
                            (ConversationLinks.parse "src/A.fs:42")
                            (Some(ConversationLink.File("src/A.fs", 42)))
                            "colon line suffix"

                        Expect.equal
                            (ConversationLinks.parse "src/A.fs#L7")
                            (Some(ConversationLink.File("src/A.fs", 7)))
                            "fragment line suffix"

                        Expect.equal
                            (ConversationLinks.parse "src/A.fs:2147483647")
                            (Some(ConversationLink.File("src/A.fs", System.Int32.MaxValue)))
                            "the largest supported preview line remains exact"

                        for link in [ "src/A.fs:2147483648"; "src/A.fs#L9223372036854775808" ] do
                            Expect.isNone
                                (ConversationLinks.parse link)
                                "out-of-range lines cannot wrap or fall back to line one"

                        match ConversationLinks.parse "https://example.test/a" with
                        | Some(ConversationLink.Web uri) ->
                            Expect.equal uri.AbsoluteUri "https://example.test/a" "HTTP target"
                        | other -> failtestf "Expected web target, got %O" other

                        for rejected in [ "javascript:alert(1)"; "file:///tmp/private"; "mailto:a@example.test"; "#L4" ] do
                            Expect.equal (ConversationLinks.parse rejected) None ("Reject " + rejected)
                ]
        ]
