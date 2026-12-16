module Galatea.Tests.TuiTests

open System
open System.Collections.Generic
open System.IO
open System.Diagnostics
open System.Text
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Expecto
open Galatea
open Galatea.Avatar
open Galatea.Core
open Galatea.Engine
open Galatea.Server
open Galatea.Terminal
open Galatea.Tui
open Galatea.Tests.EngineFixture

let private ct = CancellationToken.None
let private runId = Guid.Empty.ToString "N"

let private completed text =
    ServerEvent.Completed
        {
            runId = runId
            outcome = Outcome.Finished text
            spentTokens = 0L
        }

let private entry n event = { seq = n; event = event }

let private reply text =
    Event.ModelTurn(TurnContent.FinalText [ ContentBlock.Text text ], None)

let private root cwd : SessionSummary =
    {
        status = SessionStatus.Idle
        meta =
            {
                id = "abcd1234"
                role = SessionRole.Root
                parentId = None
                childName = None
                template = None
                readOnly = false
                title = "Sample"
                cwd = cwd
                addDirs = []
                model = "primary"
                autonomy = Autonomy.Ask
                worktree = None
                createdAt = DateTimeOffset.UnixEpoch
                updatedAt = DateTimeOffset.UnixEpoch
            }
    }

let private snapshot =
    {
        meta = (root "/").meta
        status = SessionStatus.Idle
        activeRunId = None
        pendingApprovals = Map.empty
        pendingQuestions = Map.empty
        activeChildren = []
        activeProcs = []
        latestNote = Some "remember this"
        snapshotSeq = 2L
        entries =
            [
                entry 1L (Event.Input(User, "Original request", []))
                entry 2L (reply "**Answer**\n\n```fs\nlet x = 1\n```")
            ]
    }

let private fake (tmp: TempDir) =
    let session = root (tmp.Dir "repo")

    let schedules = ResizeArray<_>()

    let env =
        {
            home = tmp.Dir "home"
            manageSchedules =
                Some(fun op _ ->
                    schedules.Add op
                    Task.FromResult(ScheduleReply.Entries []))
            remote = false
            copy = fun _ _ -> Task.FromResult(Ok ClipboardDelivery.Terminal)
            edit = fun (draft, _) _ -> Task.FromResult(Ok(draft + " edited"))
            ask = fun _ fallback _ -> Task.FromResult fallback
        }

    let commands = ResizeArray<_>()

    let client =
        {
            listModels =
                fun _ ->
                    Task.FromResult
                        [
                            {
                                name = "primary"
                                model = "main"
                                provider = "test"
                                contextWindow = None
                                maxOutputTokens = None
                                reasoningEffort = None
                                webSearch = false
                            }
                        ]
            listSessions = fun _ -> Task.FromResult [ session ]
            createSession =
                fun spec _ ->
                    Task.FromResult
                        { session with
                            meta =
                                { session.meta with
                                    id = "new"
                                    cwd = spec.cwd
                                }
                        }
            deleteSession = fun _ _ -> failtest "Unexpected delete"
            getHistory =
                fun id _ _ ->
                    Task.FromResult
                        { snapshot with
                            meta = { session.meta with id = id }
                        }
            getRun = fun _ _ _ -> Task.FromResult RunState.Unknown
            sendCommand =
                fun id cmd _ ->
                    commands.Add(id, cmd)

                    Task.FromResult(
                        match cmd with
                        | SessionCommand.UserInput _
                        | SessionCommand.NoticeInput _ -> CommandReply.Started runId
                        | SessionCommand.Fork _ -> CommandReply.Forked session
                        | SessionCommand.Btw _ -> CommandReply.Answer "Ephemeral"
                        | SessionCommand.Steer _
                        | SessionCommand.Approve _
                        | SessionCommand.AnswerQuestion _
                        | SessionCommand.Cancel
                        | SessionCommand.CancelRun _
                        | SessionCommand.Compact _
                        | SessionCommand.Rewind _
                        | SessionCommand.Rename _
                        | SessionCommand.UpdateSettings _
                        | SessionCommand.KillProc _ -> CommandReply.Accepted
                        | SessionCommand.Print _ -> CommandReply.Started runId
                    )
            uploadMedia =
                fun _ upload _ ->
                    Task.FromResult
                        {
                            fileId = "image"
                            bytes = int64 upload.bytes.Length
                            mimeType = "image/png"
                        }
            getMedia = fun _ _ _ -> failtest "Unexpected download"
            subscribe = fun _ _ _ -> failtest "Unexpected subscription"
        }

    env, client, TuiState.create { snapshot with meta = session.meta } TuiPreferences.defaults, commands, schedules

let private dispatch env client state line =
    task {
        let! result = SlashCommands.dispatch env client state line ct
        return ok result
    }

let private setupAnswers (env: LocalActions) (answers: string list) =
    let remaining = Queue<string>(answers)

    let ask _ fallback _ =
        let value =
            if remaining.Count = 0 then
                fallback
            else
                remaining.Dequeue()

        Task.FromResult value

    { env with ask = ask }

let private commands =
    testList
        "unit.commands"
        [
            test "pending questions preserve literal punctuation and wrap the full answer command" {
                use tmp = new TempDir()
                let _, _, s, _, _ = fake tmp
                let id = Guid.NewGuid().ToString "N"

                let q =
                    {
                        questionId = id
                        sessionId = s.meta.id
                        agentName = "root"
                        prompt = "Pick _one_:\n```"
                        options = [ "_v1_"; "*.log"; "**exact**" ]
                    }

                let live = TuiState.advance (ServerEvent.QuestionRequired q) s

                for width in [ 9; 80 ] do
                    let rows =
                        live.transcript.Layout(width, 60).Rows
                        |> Array.filter (fun row -> row.entryId = $"question-{id}" && row.sourceStart >= 0)

                    let body = StringBuilder()

                    for row in rows do
                        Expect.isFalse row.horizontal "no horizontal scrolling"
                        Expect.isLessThanOrEqual row.DisplayWidth width "fits at current width"
                        body.Append row.text |> ignore

                        if row.hardBreakAfter then
                            body.Append '\n' |> ignore

                    Expect.equal
                        (body.ToString())
                        $"Pick _one_:\n```\n_v1_\n*.log\n**exact**\n/answer {id} <answer>"
                        "no markup or clipping"
            }
            testCaseTask "pending questions survive reconnect and /answer waits for resolution"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let env, client, s, seen, _ = fake tmp

                    let q =
                        {
                            questionId = "q1"
                            sessionId = s.meta.id
                            agentName = "root"
                            prompt = "Pick a color"
                            options = [ "blue"; "green" ]
                        }

                    let live = TuiState.advance (ServerEvent.QuestionRequired q) s
                    let restored = TuiState.advance (ServerEvent.Snapshot live.history) s
                    Expect.equal restored.history.pendingQuestions (Map [ "q1", q ]) "pending"
                    let row = restored.transcript.Entries |> List.find (fun r -> r.id = "question-q1")

                    for term in [ q.prompt; "blue"; "green"; "/answer q1" ] do
                        Expect.stringContains row.text term "visible"

                    let! result = dispatch env client restored "/answer q1 sky blue"
                    Expect.equal result CommandEffect.Sent "sent"

                    Expect.equal
                        (Seq.exactlyOne seen)
                        (s.meta.id, SessionCommand.AnswerQuestion("q1", "sky blue"))
                        "free text"

                    let resolved = TuiState.advance (ServerEvent.QuestionResolved "q1") restored
                    Expect.equal resolved.history s.history "no committed entry"

                    Expect.isFalse
                        (resolved.transcript.Entries |> List.exists (fun r -> r.id = "question-q1"))
                        "removed"

                    let! stale = SlashCommands.dispatch env client resolved "/answer q1 late" ct
                    Expect.isError stale "stale"
                }

            testCaseTask "new and clear leave a managed checkout with its original owner"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let env, client, state, _, _ = fake tmp

                    let tree =
                        {
                            path = tmp.Dir "home/worktrees/one"
                            branch = "galatea/one"
                            baseRepo = state.meta.cwd
                            baseCommit = "base"
                        }

                    let managed =
                        TuiState.advance
                            (ServerEvent.MetadataChanged
                                { state.meta with
                                    worktree = Some tree
                                    cwd = tree.path
                                })
                            state

                    let checkedClient =
                        { client with
                            createSession =
                                fun spec ct ->
                                    Expect.equal spec.cwd tree.baseRepo "original repository"
                                    Expect.isFalse spec.worktree "independent session"
                                    client.createSession spec ct
                        }

                    for line in [ "/new"; "/clear" ] do
                        let! result = dispatch env checkedClient managed line
                        Expect.isTrue result.IsSwitch line
                }

            testCaseTask "session navigation and settled cutpoints"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let env, client, s, seen, _ = fake tmp
                    let run = dispatch env client s

                    for line in [ "/new"; "/clear"; "/resume ab"; "/fork"; "/fork 2" ] do
                        let! result = run line
                        Expect.isTrue result.IsSwitch line

                    for line in [ "/resume"; "/rewind" ] do
                        let! result = run line
                        Expect.isTrue result.IsInfo line

                    for line in
                        [
                            "/fork 0"
                            "/fork 1"
                            "/rewind -1"
                            "/rewind 3"
                            "/fork oops"
                            "/resume nope"
                        ] do
                        let! result = SlashCommands.dispatch env client s line ct
                        Expect.isError result line

                    for line in
                        [
                            "/rewind 0"
                            "/rewind 2"
                            "/rename Updated name"
                            "/compact"
                            "/compact racing tasks"
                        ] do
                        let! _ = run line
                        ()

                    for line in [ "/quit"; "/exit"; "/exit stop" ] do
                        let! result = run line
                        Expect.isTrue result.IsExit line

                    Expect.equal
                        (seen |> Seq.map snd |> List.ofSeq)
                        [
                            SessionCommand.Fork 2L
                            SessionCommand.Fork 2L
                            SessionCommand.Rewind 0L
                            SessionCommand.Rewind 2L
                            SessionCommand.Rename "Updated name"
                            SessionCommand.Compact None
                            SessionCommand.Compact(Some "racing tasks")
                            SessionCommand.Cancel
                        ]
                        "operations"
                }
            testCaseTask "model, plan, autonomy and workspace settings"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let env, client, s, seen, _ = fake tmp

                    let client =
                        { client with
                            listSessions = fun _ -> failtest "unexpected metadata lookup"
                        }

                    let! _ = dispatch env client s "/rename local"
                    Expect.equal (Seq.exactlyOne seen |> snd) (SessionCommand.Rename "local") "rename"
                    seen.Clear()

                    for line in
                        [
                            "/model"
                            "/autonomy"
                            "/model primary"
                            "/plan"
                            "/plan off"
                            "/plan on"
                            "/autonomy full"
                            "/autonomy auto"
                            "/autonomy ask"
                            "/add-dir --ro src"
                            "/add-dir tests"
                        ] do
                        let! _ = dispatch env client s line
                        ()

                    let expected =
                        [
                            Setting.Model "primary"
                            Setting.Plan true
                            Setting.Plan false
                            Setting.Plan true
                            Setting.Autonomy Autonomy.Full
                            Setting.Autonomy Autonomy.Auto
                            Setting.Autonomy Autonomy.Ask
                            Setting.AddDir(tmp.Path "repo/src", true)
                            Setting.AddDir(tmp.Path "repo/tests", false)
                        ]

                    Expect.equal
                        (seen |> Seq.map snd |> List.ofSeq)
                        (List.map (List.singleton >> SessionCommand.UpdateSettings) expected)
                        "settings"
                }
            testCaseTask "observers, child controls, procs, schedules and ephemeral answers"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let env, client, s, seen, schedules = fake tmp

                    let child =
                        {
                            name = "worker"
                            sessionId = "child"
                            parentId = s.meta.id
                        }

                    let proc =
                        {
                            procId = "proc"
                            launchCommand = "print"
                        }

                    let s =
                        { s with
                            history =
                                { s.history with
                                    activeChildren = [ child ]
                                    activeProcs = [ proc ]
                                }
                        }

                    let run = dispatch env client s

                    for line, expected in
                        [
                            "/status", "abcd"
                            "/context", "tokens"
                            "/note", "remember this"
                            "/memory", "Project"
                            "/agents", "worker"
                            "/procs", "print"
                            "/help", "Ctrl+V"
                        ] do
                        match! run line with
                        | CommandEffect.Info text -> Expect.stringContains text expected line
                        | _ -> failtest line

                    for line in
                        [
                            "/schedules"
                            "/schedules list"
                            "/schedules add --id daily --cron \"0 9 * * *\" check project"
                            "/schedules run daily"
                            "/schedules remove daily"
                        ] do
                        let! _ = run line
                        ()

                    let! unavailable =
                        SlashCommands.dispatch { env with manageSchedules = None } client s "/schedules" ct

                    Expect.equal unavailable (Error "Schedules require Galatea.Server.") "standalone"

                    match List.ofSeq schedules with
                    | [ ScheduleOp.List
                        ScheduleOp.List
                        ScheduleOp.Add job
                        ScheduleOp.Run "daily"
                        ScheduleOp.Remove "daily" ] ->
                        Expect.equal
                            (job.prompt, job.trigger, job.session.cwd)
                            ("check project", ScheduleTrigger.Cron "0 9 * * *", s.meta.cwd)
                            "schedule"
                    | _ -> failtest "wrong schedules"

                    for line in
                        [
                            "/agents steer worker hello"
                            "/agents kill worker"
                            "/agents stop abc"
                            "/procs kill proc"
                        ] do
                        let! _ = run line
                        ()

                    match! run "/btw question" with
                    | CommandEffect.Panel(AssistantMessage, _, answer) -> Expect.equal answer "Ephemeral" "reply"
                    | _ -> failtest "Missing aside"

                    let! _ = run "/review focus"

                    match List.ofSeq seen with
                    | [ ("child", SessionCommand.Steer "hello")
                        ("child", SessionCommand.Cancel)
                        ("abcd1234", SessionCommand.Cancel)
                        ("abcd1234", SessionCommand.KillProc "proc")
                        (_, SessionCommand.Btw "question")
                        (_, SessionCommand.UserInput(text, [])) ] -> Expect.stringContains text "focus" "review"
                    | _ -> failtest "Unexpected session operations"

                    Expect.equal s.history.entries snapshot.entries "history unchanged"
                }
            testCaseTask "agents page and filter children while listing working background roots"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let env, client, s, _, _ = fake tmp

                    let children =
                        [
                            for i in 1..52 ->
                                {
                                    name = if i <= 27 then $"Runner-{i}" else $"Other-{i}"
                                    sessionId = $"session-{i}"
                                    parentId = s.meta.id
                                }
                        ]

                    let session = root s.meta.cwd

                    let background =
                        {
                            meta = { session.meta with id = "busy" }
                            status = SessionStatus.Working
                        }

                    let withBackground =
                        { client with
                            listSessions =
                                fun _ ->
                                    Task.FromResult
                                        [
                                            { session with
                                                status = SessionStatus.Working
                                            }
                                            { session with
                                                meta = { session.meta with id = "idle" }
                                            }
                                            background
                                        ]
                        }

                    let state =
                        List.foldBack (fun child -> TuiState.advance (ServerEvent.ChildStarted child)) children s

                    let run = dispatch env withBackground state

                    for args, range, expected, hint in
                        [
                            "", "1-25 of 52", children[..24], "/agents 2 or /agents <filter>"
                            " 2", "26-50 of 52", children[25..49], "/agents 3 or /agents <filter>"
                            " 3", "51-52 of 52", children[50..], ""
                            " uNNeR", "1-25 of 27", children[..24], "/agents uNNeR 2 or /agents <filter>"
                            " runner 2", "26-27 of 27", children[25..26], ""
                            " ION-52", "1-1 of 1", children[51..], ""
                            " -1", "1-11 of 11", children[0] :: children[9..18], ""
                        ] do
                        let! actual = run ("/agents" + args)

                        let rows =
                            [
                                yield $"Showing {range} active children"
                                for child in expected do
                                    yield $"{child.name} · {child.sessionId}"
                                if hint <> "" then
                                    yield hint
                                yield $"busy · Working · Sample · {s.meta.cwd}"
                            ]

                        Expect.equal actual (CommandEffect.Info(String.concat "\n" rows)) args

                    let query args =
                        SlashCommands.dispatch env client state ("/agents " + args) ct

                    for filter in [ "+2"; "nonexistent"; "nonexistent 1" ] do
                        let! result = query filter
                        Expect.equal result (Ok(CommandEffect.Info "No matching active children.")) filter

                    let! missing = query "nonexistent 2"
                    Expect.equal missing (Error "No matching active children.") "empty filter result has no pages"

                    for page in [ "0"; "4"; "2147483647" ] do
                        let! result = query page

                        Expect.equal
                            result
                            (Error "Expected a page from 1 to 3 (use /agents <filter> 1 to search by ID).")
                            page

                    for page in [ "runner 3"; "runner bad"; "runner +2"; "nonexistent 0" ] do
                        let! result = query page
                        Expect.isError result page
                }
            testCaseTask "agents resolve exact IDs before prefixes and disambiguate duplicate names for all controls"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let env, client, s, seen, _ = fake tmp

                    let child name id =
                        {
                            name = name
                            sessionId = id
                            parentId = s.meta.id
                        }

                    let children =
                        [
                            child "worker" "abcdef11-long"
                            child "worker" "abcdef22-long"
                            child "unique" "session"
                            child "other" "session-longer"
                        ]

                    let state =
                        List.foldBack (fun child -> TuiState.advance (ServerEvent.ChildStarted child)) children s

                    let run = dispatch env client state

                    for target in [ "worker"; "abc" ] do
                        for line in
                            [
                                $"/agents steer {target} wait"
                                $"/agents kill {target}"
                                $"/agents focus {target}"
                            ] do
                            match! SlashCommands.dispatch env client state line ct with
                            | Ok _ -> failtestf "Ambiguous command accepted: %s" line
                            | Error message ->
                                for expected in [ "Ambiguous"; "abcdef11"; "abcdef22" ] do
                                    Expect.stringContains message expected line

                    for target, expected in
                        [
                            "abcdef1", Some "abcdef11-long"
                            "abcdef22-long", Some "abcdef22-long"
                            "session", Some "session"
                            "other", Some "session-longer"
                            "off", None
                        ] do
                        let! focus = run ("/agents focus " + target)
                        Expect.equal focus (CommandEffect.FocusAgent expected) target

                    let! focus = run "/agents focus abcdef22-long"

                    let focused =
                        match focus with
                        | CommandEffect.FocusAgent target -> TuiState.focusAgent target state
                        | _ -> failtest "Expected a focus command"

                    let delta id text =
                        TuiState.advance (ServerEvent.Delta(runId, id, "worker", text))

                    let live =
                        focused |> delta "abcdef11-long" "hidden" |> delta "abcdef22-long" "selected"

                    Expect.equal live.streams (Map [ "abcdef22-long", [ "selected" ] ]) "only the selected worker"
                    Expect.equal live.childStreaming (Set.singleton "abcdef11-long") "distinct activity"
                    Expect.equal (List.last live.transcript.Entries).text "selected" "visible stream"

                    let call =
                        {
                            id = "same"
                            name = "read"
                            args = "{}"
                        }

                    let tool agent event =
                        TuiState.advance (ServerEvent.ToolEvent(runId, agent, "worker", event))

                    let running =
                        live
                        |> tool "abcdef11-long" (ToolEvent.Started call)
                        |> tool "abcdef22-long" (ToolEvent.Started call)

                    Expect.equal running.childTools (Set.singleton ("abcdef11-long", call.id)) "hidden worker"

                    let doneHidden =
                        running
                        |> tool
                            "abcdef11-long"
                            (ToolEvent.Finished
                                {
                                    callId = call.id
                                    output = Fixtures.output "hidden"
                                })

                    Expect.equal doneHidden.tools (Map [ ("abcdef22-long", call.id), call ]) "visible call remains"
                    Expect.isEmpty doneHidden.childTools "hidden call removed"

                    Expect.isEmpty seen "local focus and ambiguous commands never reach the engine"
                    let! _ = run "/agents steer abcdef1 keep\ngoing"
                    let! _ = run "/agents kill abcdef2"
                    let! _ = run "/agents kill session"

                    Expect.equal
                        (List.ofSeq seen)
                        [
                            "abcdef11-long", SessionCommand.Steer "keep\ngoing"
                            "abcdef22-long", SessionCommand.Cancel
                            "session", SessionCommand.Cancel
                        ]
                        "resolved session IDs"
                }
            testCaseTask "local editor, attachments, theme, avatar, search and copy"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let env, client, s, seen, _ = fake tmp
                    let run = dispatch env client (TuiState.edit (TextEditor "draft") s)

                    match! run "/editor" with
                    | CommandEffect.Draft "draft edited" -> ()
                    | _ -> failtest "draft"

                    let path = Path.Combine(AppContext.BaseDirectory, "Golden", "companion", "pose.png")

                    match! run ("/paste " + path) with
                    | CommandEffect.Attach image -> Expect.equal image.bytes (FileInfo(path).Length) "uploaded"
                    | _ -> failtest "attachment"

                    for line in [ "/copy"; "/theme"; "/avatar" ] do
                        let! result = run line
                        Expect.isTrue result.IsInfo line

                    for line in
                        [
                            "/theme dark"
                            "/avatar companion"
                            "/avatar cells"
                            "/avatar kitty"
                            "/avatar sixel"
                            "/avatar 3d"
                            "/avatar off"
                        ] do
                        let! result = run line
                        Expect.isTrue result.IsPreferences line

                    for extension in [ ".pmx"; ".VRM" ] do
                        let path = tmp.Write ("model" + extension) ""

                        match! run ("/avatar " + path) with
                        | CommandEffect.Preferences prefs ->
                            Expect.equal prefs.avatarMode AvatarMode.Model3D "unified avatar mode"
                            Expect.equal prefs.avatarModelPath (Some path) "selected local model"
                        | _ -> failtest "avatar path"

                    match! run "/search answer" with
                    | CommandEffect.Search query ->
                        let searched = TuiState.search query s
                        Expect.equal searched.matches (Set.singleton "2") "match"
                        Expect.equal searched.history s.history "client only"
                    | _ -> failtest "search"

                    Expect.isEmpty seen "local commands"
                }
            testCaseTask "terminal commands preserve the editor and attachments when suspension is refused"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let env, client, s, _, _ = fake tmp

                    let image =
                        {
                            fileId = "photo"
                            bytes = 1L
                            mimeType = "image/png"
                        }

                    for line in
                        [
                            "/editor\ndraft"
                            "/editor\tdraft"
                            "/editor\rdraft"
                            "  /editor draft"
                            "/config"
                            "/setup"
                        ] do
                        let submitted = TuiState.edit (TextEditor line) { s with images = [ image ] }
                        let mutable calls = 0

                        let suspend () =
                            calls <- calls + 1
                            false

                        let started, state =
                            Interactive.beginCommand line false submitted suspend (fun () ->
                                failtest "ran over raw terminal")

                        Expect.equal (calls, started) (1, false) line

                        Expect.isTrue
                            (obj.ReferenceEquals(state.editor, submitted.editor))
                            "editor with cursor and undo"

                        Expect.equal state.images [ image ] "attachment retained"

                        if line.Contains("draft", StringComparison.Ordinal) then
                            let! effect = dispatch env client submitted line
                            Expect.equal effect (CommandEffect.Draft "draft edited") "command stripped"
                }
            testCaseTask "oversize paste leaves the draft alone and rejects images above 8 MiB before upload"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let env, client, s, _, _ = fake tmp
                    let full = TuiState.edit (TextEditor(String('x', 1048576))) s
                    let unchanged = TuiState.edit (full.editor.Insert "y") full
                    Expect.equal unchanged.editor.Length 1048576 "at limit"
                    Expect.equal (List.last unchanged.transcript.Entries).text "Draft exceeds 1 MiB." "visible refusal"

                    let path = tmp.Path "large.png"

                    do
                        use file = File.Create path
                        file.SetLength(8L * 1024L * 1024L + 1L)

                    try
                        let! _ = dispatch env client s ("/paste " + path)
                        failtest "oversized image uploaded"
                    with :? InvalidDataException as ex ->
                        Expect.stringContains ex.Message "8388608" "read limit"
                }
            testCaseTask "remote commands keep local shell, skills and files separate from server paths"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let local, client, s, seen, schedules = fake tmp
                    let env = { local with remote = true }
                    tmp.Write "repo/.galatea/skills/repocheck/SKILL.md" "repo skill" |> ignore
                    tmp.Write "home/skills/usercheck/SKILL.md" "user skill" |> ignore
                    tmp.Write "repo/repo-file" "" |> ignore

                    for line in [ "/diff"; "/memory" ] do
                        match! SlashCommands.dispatch env client s line ct with
                        | Error reason -> Expect.stringContains reason "local-only" line
                        | Ok _ -> failtestf "remote %s succeeded" line

                    let complete env (text: string) =
                        SlashCommands.completions env s.meta.cwd (TextEditor text)

                    for prefix in [ "/repoc"; "@repo-f" ] do
                        Expect.isSome (complete local prefix) "local fixture is visible"
                        Expect.isNone (complete env prefix) "no remote project lookup"

                    Expect.isSome (complete env "/userc") "user skill completion"
                    let! unknown = SlashCommands.dispatch env client s "/repocheck" ct
                    Expect.isError unknown "no project skills"

                    match! dispatch env client s "!pwd" with
                    | CommandEffect.Panel(Shell, _, text) ->
                        Expect.equal (text.Trim()) Environment.CurrentDirectory "client cwd"
                    | _ -> failtest "missing shell output"

                    Expect.isEmpty seen "no server input"
                    let! _ = dispatch env client s "/usercheck"

                    Expect.equal
                        (List.ofSeq seen)
                        [ s.meta.id, SessionCommand.UserInput("user skill\n", []) ]
                        "user skill"

                    let alias = tmp.Path "alias"
                    Directory.CreateSymbolicLink(alias, s.meta.cwd) |> ignore

                    let! _ =
                        dispatch env client s $"/schedules add --id later --once 2099-01-01 --cwd '{alias}' check"

                    let! unavailable =
                        SlashCommands.dispatch { env with manageSchedules = None } client s "/schedules" ct

                    Expect.equal unavailable (Error "Schedules require Galatea.Server.") "standalone"

                    match List.ofSeq schedules with
                    | [ ScheduleOp.Add job ] ->
                        Expect.equal (job.session.cwd, job.session.env) (alias, Map.empty) "untouched server path"
                    | _ -> failtest "expected one remote schedule"
                }
            testSequenced
            <| testCaseTask
                "shell strips credentials and diff uses clean host PATH without repository helpers"
                (fun () ->
                    task {
                        use tmp = new TempDir()
                        let env, client, s, _, _ = fake tmp
                        let git = GitFixture.run s.meta.cwd
                        git [ "init"; "-q" ]
                        let file = tmp.Write "repo/tracked.txt" "old\n"
                        git [ "add"; "tracked.txt" ]
                        File.WriteAllText(file, "new\n")

                        let executable path body =
                            let script = tmp.Write path ("#!/bin/sh\n" + body)
                            File.SetUnixFileMode(script, enum<UnixFileMode> 0o700)
                            script

                        let hook = executable "hook" $"echo ran > '{tmp.Root}/called'\n"

                        for key in [ "core.fsmonitor"; "diff.external" ] do
                            git [ "config"; key; hook ]

                        let originalPath = Environment.GetEnvironmentVariable "PATH"
                        let originalKey = Environment.GetEnvironmentVariable "OPENAI_API_KEY"
                        let gitPath = GitFixture.quotedGitPath (nonNull originalPath)
                        executable "bin/git" $"echo \"$PATH\"\nexec {gitPath} \"$@\"\n" |> ignore
                        let bin = tmp.Path "bin"

                        try
                            Environment.SetEnvironmentVariable("OPENAI_API_KEY", "test-secret")

                            match! dispatch env client s "!env" with
                            | CommandEffect.Panel(Shell, title, text) ->
                                Expect.stringContains title "exit 0" "env ran"
                                Expect.stringContains text "PATH=" "received launch environment"

                                Expect.isFalse
                                    (text.Contains("OPENAI_API_KEY", StringComparison.Ordinal))
                                    "no credentials"
                            | _ -> failtest "missing environment"

                            Environment.SetEnvironmentVariable("PATH", $".:relative::{bin}")

                            match! dispatch env client s "/diff" with
                            | CommandEffect.Panel(TranscriptKind.Notice, title, text) ->
                                Expect.stringContains title "exit 0" "git ran"
                                Expect.equal (text.Split('\n')[0]) bin "only absolute search directories"
                                Expect.stringContains text "tracked.txt" "real diff stat"
                                Expect.isFalse (File.Exists(tmp.Path "called")) "repository hooks disabled"
                            | _ -> failtest "missing diff"
                        finally
                            Environment.SetEnvironmentVariable("PATH", originalPath)
                            Environment.SetEnvironmentVariable("OPENAI_API_KEY", originalKey)
                    })
            testCaseTask "config edits preserve invalid original, replace valid file privately"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let env, client, s, _, _ = fake tmp
                    let path = tmp.Write "home/config.json" "{}"

                    let edit text =
                        let editor =
                            { env with
                                edit =
                                    fun (_, ext) _ ->
                                        Expect.equal ext ".json" "extension"
                                        Task.FromResult(Ok text)
                            }

                        SlashCommands.dispatch editor client s "/config" ct

                    for text in [ "{"; """{"maxSteps":0}""" ] do
                        let! result = edit text

                        Expect.equal
                            (Result.map ignore result)
                            (Config.parseConfig (bytes text) |> Result.map ignore)
                            "specific validation"

                        Expect.equal (File.ReadAllText path) "{}" "original"

                    let! result = edit """{"autonomy":"full"}"""
                    Expect.isOk result "valid"

                    Expect.equal
                        (mode path, (ok (Config.loadConfig env.home)).autonomy)
                        (0o600, Autonomy.Full)
                        "new private config"
                }
            testCaseTask "setup prompts produce validated private config and leave existing config alone"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let env, client, s, _, _ = fake tmp
                    let! _ = dispatch env client s "/setup"
                    let config = Config.loadConfig env.home |> ok

                    Expect.equal
                        (config.providers.Head.apiKeyEnv, config.defaultModel, config.autonomy)
                        (Some "OPENAI_API_KEY", Some "gpt-5", Autonomy.Auto)
                        "answers"

                    Expect.equal (mode env.home, mode (tmp.Path "home/config.json")) (0o700, 0o600) "private"
                    let! again = SlashCommands.dispatch env client s "/setup" ct
                    Expect.equal again (Error "config.json exists. Use /config to edit it.") "protected"
                    Expect.equal (Config.loadConfig env.home |> ok) config "unchanged"
                }
            for name, kind, model, key in
                [
                    "anthropic", ProviderKind.Anthropic, "claude-sonnet-4-5", Some "ANTHROPIC_API_KEY"
                    "gemini", ProviderKind.Gemini, "gemini-2.5-pro", Some "GEMINI_API_KEY"
                    "chatgpt", ProviderKind.ChatGpt, "gpt-5", None
                    "openai-compat", ProviderKind.OpenAICompat, "llama3.2", None
                ] do
                testCaseTask $"setup uses {name} defaults"
                <| fun () ->
                    task {
                        use tmp = new TempDir()
                        let env, client, s, _, _ = fake tmp
                        let! effect = dispatch (setupAnswers env [ name ]) client s "/setup"
                        let config = Config.loadConfig env.home |> ok
                        let source = List.exactlyOne config.providers
                        let binding = List.exactlyOne config.models
                        Expect.equal (source.name, source.kind, source.apiKeyEnv) (name, kind, key) "provider"

                        Expect.equal
                            (binding.provider, binding.model, config.defaultModel)
                            (name, model, Some model)
                            "model"

                        let url =
                            if kind = ProviderKind.OpenAICompat then
                                Some "http://127.0.0.1:11434/v1"
                            else
                                None

                        Expect.equal source.baseUrl url "base URL"

                        if kind = ProviderKind.ChatGpt then
                            Expect.equal
                                effect
                                (CommandEffect.Info
                                    "Saved config.json. Run galatea auth login to start. Restart the engine to load it.")
                                "login"
                    }
            testCaseTask "setup skips the ChatGPT key prompt"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let env, client, s, _, _ = fake tmp
                    let chat = setupAnswers env [ "chatgpt"; "custom"; "ask" ]
                    let! _ = dispatch chat client s "/setup"
                    let config = Config.loadConfig chat.home |> ok
                    Expect.equal (config.providers.Head.apiKeyEnv, config.autonomy) (None, Autonomy.Ask) "no key prompt"
                }
            testCaseTask "setup accepts a named key for a compatible endpoint"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let env, client, s, _, _ = fake tmp
                    let url = "https://models.example/v1"

                    let custom =
                        setupAnswers env [ "openai-compat"; url; "custom"; "LOCAL_KEY_2"; "full" ]

                    let! effect = dispatch custom client s "/setup"
                    let config = Config.loadConfig custom.home |> ok
                    let source = List.exactlyOne config.providers
                    Expect.equal (source.baseUrl, source.apiKeyEnv) (Some url, Some "LOCAL_KEY_2") "endpoint"
                    Expect.equal (config.defaultModel, config.autonomy) (Some "custom", Autonomy.Full) "overrides"

                    Expect.equal
                        effect
                        (CommandEffect.Info
                            "Saved config.json. Set LOCAL_KEY_2 to start. Restart the engine to load it.")
                        "next step"
                }
            for reason, answers in
                [
                    "unknown provider", [ "unknown" ]
                    "empty model", [ "openai"; "  " ]
                    "unknown autonomy", [ "chatgpt"; "model"; "unknown" ]
                    "missing key", [ "anthropic"; "model"; "" ]
                    "invalid key", [ "gemini"; "model"; "NOT-A-KEY" ]
                    "non-ASCII key", [ "openai-compat"; "http://localhost"; "model"; "KÉY" ]
                    "relative base URL", [ "openai-compat"; "/v1" ]
                    "hostless base URL", [ "openai-compat"; "http:///v1" ]
                    "credentialed base URL", [ "openai-compat"; "http://user:pass@localhost/v1" ]
                    "non-HTTP base URL", [ "openai-compat"; "file:///tmp" ]
                ] do
                testCaseTask $"setup rejects {reason} without writing config"
                <| fun () ->
                    task {
                        use tmp = new TempDir()
                        let env, client, s, _, _ = fake tmp
                        let! result = SlashCommands.dispatch (setupAnswers env answers) client s "/setup" ct
                        Expect.isError result reason
                        Expect.isFalse (File.Exists(tmp.Path "home/config.json")) "no partial config"
                    }
            test "preferences round-trip, built-in and confined VS Code themes, no-follow" {
                use tmp = new TempDir()

                let prefs =
                    {
                        theme = ClientTheme.Custom "ink"
                        avatarMode = AvatarMode.Companion
                        avatarDisplay = Some AvatarDisplay.Kitty
                        avatarPack = Some "blue"
                        avatarModelPath = Some "/path/model.pmx"
                        shareShellOutput = true
                    }

                Expect.isFalse (TuiPreferences.load tmp.Root |> ok).shareShellOutput "private default"

                let model =
                    { prefs with
                        avatarMode = AvatarMode.Model3D
                        avatarModelPath = Some "/tmp/avatar.vrm"
                    }

                TuiPreferences.save tmp.Root model
                Expect.equal (TuiPreferences.load tmp.Root |> ok) model "3d round trip"
                Expect.equal (TuiPreferences.modeName model.avatarMode) "3d" "persisted key"
                Expect.equal (TuiPreferences.model3D model |> ok).Model "/tmp/avatar.vrm" "VRM options"
                tmp.Write "tui.json" """{"avatarMode":"pmx"}""" |> ignore
                Expect.isError (TuiPreferences.load tmp.Root) "no legacy PMX mode"
                TuiPreferences.save tmp.Root prefs
                Expect.equal (TuiPreferences.load tmp.Root |> ok) prefs "round trip"
                Expect.equal (mode (tmp.Path "tui.json")) 0o600 "private"

                let theme =
                    tmp.Write "themes/ink.json" """{"colors":{"editor.background":"#123456"}}"""

                File.CreateSymbolicLink(tmp.Path "themes/linked.json", theme) |> ignore
                let themes, warnings = TuiPreferences.themes tmp.Root
                Expect.isNonEmpty warnings "linked theme refused"
                Expect.equal (VsCodeTheme.parseArgument themes "dark") (Ok ClientTheme.Dark) "built-in"
                Expect.equal (VsCodeTheme.parseArgument themes "ink") (Ok prefs.theme) "custom"
                Expect.isError (VsCodeTheme.parseArgument themes "linked") "symlink"
                let linked = tmp.Dir "linked"

                File.CreateSymbolicLink(Path.Combine(linked, "tui.json"), tmp.Path "tui.json")
                |> ignore

                Expect.isError (TuiPreferences.load linked) "do not follow"
            }
            testCaseTask "shared shell output and repository skills are notice commands on the wire and in the journal"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let env, _, _, seen, _ = fake tmp
                    let repo = tmp.Dir "repo"

                    tmp.Write "repo/.galatea/skills/check/SKILL.md" "repository instruction $ARGUMENTS"
                    |> ignore

                    use engine = new SessionEngine(env.home, Config.parseConfig "{}"B |> ok)
                    let real = InProcessEngineClient.create engine
                    let! root = real.createSession (ServerTests.create repo) ct

                    let client =
                        { real with
                            sendCommand =
                                (fun id cmd ct ->
                                    let decoded = Api.encode Api.writeCommand cmd |> Api.decode (Api.command id)
                                    seen.Add(id, decoded)
                                    real.sendCommand id decoded ct)
                        }

                    let s = TuiState.create { snapshot with meta = root.meta } TuiPreferences.defaults
                    let! _ = dispatch env client s "!printf private"
                    Expect.isEmpty seen "local default"
                    let! shared = dispatch env client s "!share"

                    let prefs =
                        match shared with
                        | CommandEffect.Preferences p -> p
                        | _ -> failtest "share"

                    let run = dispatch env client { s with prefs = prefs }
                    let! _ = run "/diff"
                    Expect.isEmpty seen "diff never shared"

                    for line in [ "!printf shared-evidence"; "/check evidence" ] do
                        let! _ = run line
                        let! _ = ServerTests.idle client root.meta.id
                        ()

                    let! history = client.getHistory root.meta.id 0L ct

                    let notices =
                        history.entries
                        |> List.choose (fun e ->
                            match e.event with
                            | Event.Input(InputSource.Notice, text, []) -> Some text
                            | Event.Input _ -> failtest "unexpected trusted input or attachment"
                            | _ -> None)

                    Expect.equal
                        (List.ofSeq seen |> List.map snd)
                        (List.map SessionCommand.NoticeInput notices)
                        "persisted as Notice"

                    Expect.equal notices.Length 2 "both sources"
                    Expect.stringContains notices.Head "shared-evidence" "shell"
                    Expect.stringContains notices[1] "repository instruction evidence" "skill"
                }
        ]


let private approval key =
    {
        runId = runId
        approvalId = key
        sessionId = "abcd1234"
        callId = "call"
        agentName = "reviewer"
        toolName = "shell"
        action = "echo hello"
        reason = "Needs review"
    }

let private call: ToolCall =
    {
        id = "tool"
        name = "read"
        args = "args"
    }

let private result =
    {
        callId = call.id
        output =
            {
                content = "contents"
                images = []
                spillId = None
                isError = false
            }
    }

let private screen (device: TestTerminalDevice) text =
    task {
        let! shown =
            TestSupport.TestWait.Until((fun () -> device.Contains text), TimeSpan.FromSeconds 4.)

        if not shown then
            failtestf "No %s in:\n%s" text device.Text
    }

let private arrangedApproval runner frameWidth width height s =
    let (_, shown), frame =
        TuiView.frame
            Backdrop.Off
            runner
            TerminalCapabilities.Unknown
            TerminalTheme.avatarPalette
            (struct (frameWidth, height))
            s
            None
            ignore

    let bounds =
        {
            X = 0
            Y = 0
            Width = width
            Height = height
        }

    let root = UiLayout.arrange UiViewState.Empty "composer" frame.Element bounds bounds

    let heading =
        UiLayout.tryFind (fun node -> node.Element.Key = "approval") root |> Option.get

    root, heading, shown

let private approvalLayout runner width height s =
    arrangedApproval runner 100 width height s

let private views =
    testList
        "unit.views"
        [
            test "stream projection, tool pairing, director and rewind" {
                use tmp = new TempDir()
                let _, _, s, _, _ = fake tmp
                let step = TuiState.advance
                let working = step (ServerEvent.StatusChanged SessionStatus.Working) s
                let typing = step (ServerEvent.Delta(runId, s.meta.id, "root", "streaming")) working
                Expect.isTrue (typing.director.IsThinking && typing.director.IsStreaming) "active"
                Expect.equal (List.last typing.transcript.Entries).text "streaming" "delta"

                let turn = Event.ModelTurn(TurnContent.ToolCalls [ TurnBlock.Call call ], None)

                let tools =
                    typing
                    |> step (ServerEvent.EntryCommitted(entry 3L turn))
                    |> step (ServerEvent.ToolEvent(runId, s.meta.id, "root", ToolEvent.Started call))

                Expect.isTrue tools.director.IsRunningTool "running tool"
                Expect.equal tools.transcript.Entries.Length 3 "one tool, stream replaced"
                let waiting = step (ServerEvent.ApprovalRequired(approval "one")) tools
                Expect.isTrue waiting.director.HasQuestion "question"

                let committed =
                    waiting
                    |> step (ServerEvent.ApprovalResolved "one")
                    |> step (ServerEvent.EntryCommitted(entry 4L (Event.ToolResult result)))

                Expect.isEmpty committed.tools "commit retires the live root call"
                Expect.equal committed.transcript.Entries.Length 3 "no duplicate tool row before Finished"

                let doneState =
                    committed
                    |> step (ServerEvent.ToolEvent(runId, s.meta.id, "root", ToolEvent.Finished result))
                    |> step (completed "ok")

                Expect.equal doneState.director.CompletedTurnRevision 1 "completed"
                let card = List.last doneState.transcript.Entries
                Expect.stringContains card.text "contents" "output"
                Expect.equal (snd card.summary.parts.Head) "read" "tool name retained after completion"

                let rewound =
                    step (ServerEvent.EntryCommitted(entry 5L (Event.Rewind 2L))) doneState

                Expect.equal rewound.history.entries s.history.entries "active path only"
                Expect.equal rewound.history.snapshotSeq 5L "watermark remains monotonic"
            }
            test "reconnect replaces uncommitted activity when only the run ID changes" {
                use tmp = new TempDir()
                let _, _, s, _, _ = fake tmp
                let step = TuiState.advance
                let active = step (ServerEvent.StatusChanged SessionStatus.Working) s
                let tool = ServerEvent.ToolEvent(runId, s.meta.id, "root", ToolEvent.Started call)
                let delta = ServerEvent.Delta(runId, s.meta.id, "root", "uncommitted")

                for first in [ delta; tool; ServerEvent.ApprovalRequired(approval "pending") ] do
                    Expect.equal (step first active).history.activeRunId (Some runId) "remember the first run event"

                let previous = active |> step tool |> step delta

                let reconnect id =
                    step
                        (ServerEvent.Snapshot
                            { active.history with
                                activeRunId = Some id
                            })
                        previous

                let same = reconnect runId
                Expect.equal (same.streams, same.tools) (previous.streams, previous.tools) "same run"
                let next = reconnect (Guid.NewGuid().ToString "N")
                Expect.isEmpty next.streams "discard prior text"
                Expect.isEmpty next.tools "discard prior calls"
                Expect.isFalse next.director.IsRunningTool "clear tool indicator"
            }
            test "1,024 active children stream and run parallel tools without touching the transcript" {
                use tmp = new TempDir()
                let _, _, s, _, _ = fake tmp

                let children =
                    [
                        for i in 1..1024 ->
                            {
                                name = $"worker-{i}"
                                sessionId = $"child-{i}"
                                parentId = s.meta.id
                            }
                    ]

                let live =
                    { snapshot with
                        status = SessionStatus.Working
                        activeRunId = Some runId
                        activeChildren = children
                    }

                let step = TuiState.advance

                let root =
                    s
                    |> step (ServerEvent.Snapshot live)
                    |> step (ServerEvent.Delta(runId, s.meta.id, "root", "root only"))

                let unchanged (state: TuiState) =
                    Expect.isTrue (obj.ReferenceEquals(root.transcript, state.transcript)) "no transcript rebuild"
                    Expect.equal state.streams root.streams "only the root stream"
                    Expect.isEmpty state.tools "no projected calls"
                    Expect.isEmpty state.notices "no result panels"
                    Expect.equal state.transcript.Entries.Length 3 "two committed entries and root"

                let mutable burst = root

                for child in children do
                    for _ in 1..3 do
                        burst <- step (ServerEvent.Delta(runId, child.sessionId, child.name, "hidden")) burst

                unchanged burst
                Expect.equal burst.childStreaming.Count 1024 "one marker per streaming child"

                for child in children do
                    for tool in [ call; { call with id = "other" } ] do
                        burst <-
                            step
                                (ServerEvent.ToolEvent(runId, child.sessionId, child.name, ToolEvent.Started tool))
                                burst

                unchanged burst
                Expect.isEmpty burst.childStreaming "tool start retires the stream"
                Expect.equal burst.childTools.Count 2048 "agent and call ID distinguish parallel calls"

                for child in children do
                    burst <-
                        step
                            (ServerEvent.ToolEvent(runId, child.sessionId, child.name, ToolEvent.Finished result))
                            burst

                    burst <- step (ServerEvent.Delta(runId, child.sessionId, child.name, "more")) burst

                unchanged burst
                Expect.isTrue burst.director.IsRunningTool "other calls still active"
                Expect.equal (burst.childStreaming.Count, burst.childTools.Count) (1024, 1024) "remaining activity"

                let reduced =
                    { live with
                        activeChildren = [ children.Head ]
                    }

                let changed =
                    children.Tail
                    |> List.fold (fun state child -> step (ServerEvent.ChildStopped child.sessionId) state) burst

                unchanged changed

                for state in [ changed; step (ServerEvent.Snapshot reduced) burst ] do
                    Expect.equal state.childStreaming (Set.singleton "child-1") "pruned streams"
                    Expect.equal state.childTools (Set.singleton ("child-1", "other")) "pruned calls"

                let empty = step (ServerEvent.ChildStopped children.Head.sessionId) changed
                unchanged empty

                for state in
                    [
                        empty
                        step (ServerEvent.StatusChanged SessionStatus.Idle) burst
                        step (completed "done") burst
                        step (ServerEvent.Snapshot { live with snapshotSeq = 3L }) burst
                    ] do
                    Expect.isEmpty state.childTools "tool markers cleared"
                    Expect.isEmpty state.childStreaming "stream markers cleared"
                    Expect.isFalse state.director.IsRunningTool "no running tools"
            }
            test "changing focus keeps root activity, moves active calls off screen and retires finished tools" {
                use tmp = new TempDir()
                let _, _, s, _, _ = fake tmp

                let delta name =
                    TuiState.advance (ServerEvent.Delta(runId, (if name = "root" then s.meta.id else name), name, name))

                let start name =
                    TuiState.advance (
                        ServerEvent.ToolEvent(
                            runId,
                            (if name = "root" then s.meta.id else name),
                            name,
                            ToolEvent.Started call
                        )
                    )

                let finish name =
                    TuiState.advance (
                        ServerEvent.ToolEvent(
                            runId,
                            (if name = "root" then s.meta.id else name),
                            name,
                            ToolEvent.Finished result
                        )
                    )

                let focus = TuiState.focusAgent

                let first =
                    s
                    |> start "root"
                    |> delta "root"
                    |> delta "first"
                    |> start "second"
                    |> focus (Some "first")
                    |> start "first"
                    |> delta "first"
                    |> focus (Some "first")

                Expect.equal (first.tools.Count, first.streams.Count) (2, 2) "visible root and focused activity"
                Expect.isEmpty first.childStreaming "focused stream is not counted twice"
                let switched = focus (Some "second") first
                Expect.equal switched.streams (Map [ s.meta.id, [ "root" ] ]) "root stream retained"
                Expect.equal switched.tools (Map [ (s.meta.id, call.id), call ]) "root call retained"
                Expect.equal switched.childStreaming (Set.singleton "first") "hidden stream tracked"
                let finished = switched |> finish "first" |> finish "second"
                Expect.isEmpty finished.childTools "calls retired across focus changes"
                Expect.equal (snd (List.exactlyOne finished.notices)).text "contents" "only focused result"
                let visible = finished |> start "second" |> delta "second"
                Expect.equal visible.focusedAgent (Some "second") "following child"

                for event in
                    [
                        ServerEvent.StatusChanged SessionStatus.Idle
                        completed "done"
                        ServerEvent.EntryCommitted(entry 3L (Event.Rewind 1L))
                        ServerEvent.Snapshot
                            { snapshot with
                                status = SessionStatus.Working
                                snapshotSeq = 3L
                            }
                    ] do
                    Expect.isNone (TuiState.advance event visible).focusedAgent $"focus cleared by {event}"

                let off = focus None visible
                Expect.isEmpty off.notices "old child panels hidden"
                Expect.equal (off.tools, off.streams) (switched.tools, switched.streams) "root only"

                for pruned in
                    [
                        TuiState.advance (ServerEvent.ChildStopped "second") visible
                        TuiState.advance
                            (ServerEvent.Snapshot
                                { snapshot with
                                    status = SessionStatus.Working
                                    activeRunId = Some runId
                                })
                            visible
                    ] do
                    Expect.equal (pruned.tools, pruned.streams) (off.tools, off.streams) "prune inactive focus"

                    Expect.isFalse
                        (pruned.transcript.Entries
                         |> List.exists (fun row -> row.id = "tool-second-tool"))
                        "removed from cached rows"
            }
            test "child events and continuing snapshots disambiguate focused streams, tools and approvals" {
                use tmp = new TempDir()
                let _, _, s, _, _ = fake tmp
                let id = "abcdef11-long"

                let worker =
                    {
                        name = "worker"
                        sessionId = id
                        parentId = "alpha"
                    }

                let other =
                    { worker with
                        sessionId = "abcdef22-long"
                        parentId = "beta"
                    }

                let step = TuiState.advance

                let tool event =
                    step (ServerEvent.ToolEvent(runId, id, worker.name, event))

                let delta = step (ServerEvent.Delta(runId, id, worker.name, "typing"))

                let request =
                    { approval "one" with
                        sessionId = id
                        agentName = worker.name
                        action = "one\ntwo"
                    }

                let focused =
                    s |> step (ServerEvent.ChildStarted worker) |> TuiState.focusAgent (Some id)

                let title key (state: TuiState) =
                    let row = state.transcript.Entries |> List.find (fun row -> row.id = key)
                    snd row.summary.parts.Head

                let streaming = delta focused

                let running =
                    focused
                    |> tool (ToolEvent.Started call)
                    |> delta
                    |> step (ServerEvent.ApprovalRequired request)

                let runner = AvatarDirectorRunner 120.
                let label = "worker·abcdef11"
                Expect.equal (title $"stream-{id}" streaming) "worker" "unique at first"

                for update in
                    [
                        (fun (_: HistorySnapshot) -> step (ServerEvent.ChildStarted other))
                        ServerEvent.Snapshot >> step
                    ] do
                    let duplicate (state: TuiState) =
                        update
                            { state.history with
                                status = SessionStatus.NeedsApproval
                                activeChildren = [ worker; other ]
                            }
                            state

                    let live = duplicate streaming
                    Expect.equal (title $"stream-{id}" live) label "stream alone"
                    Expect.isTrue (obj.ReferenceEquals(live.stable, streaming.stable)) "reuse committed rows"
                    let both = duplicate running
                    Expect.equal (title $"tool-{id}-{call.id}" both) $"{label} · read" "running tool"
                    Expect.equal (title $"stream-{id}" both) label "stream alongside tool"
                    Expect.equal (title "approval-one" both) $"{label} · shell" "expanded approval"
                    let _, heading, _ = approvalLayout runner 100 24 both

                    match heading.Element.Node with
                    | Label([ [ span ] ], _) -> Expect.stringContains span.Text $"{label} · shell" "approval tray"
                    | _ -> failtest "expected approval heading"

                let gone =
                    running
                    |> step (ServerEvent.ChildStopped id)
                    |> tool (ToolEvent.Finished result)

                Expect.equal (title "approval-one" gone) "worker · shell" "approval retains the submitted name"
                Expect.equal (title "local-1" gone) "worker · tool" "finished tool retains the event name"
            }
            test "only the current oversized approval expands in the transcript" {
                use tmp = new TempDir()
                let _, _, s, _, _ = fake tmp

                let pending =
                    [
                        for i in 1..1024 do
                            let id = $"request-{i}"

                            yield
                                id,
                                { approval id with
                                    action = $"first line\n{id}"
                                }
                    ]
                    |> Map.ofList

                let waiting =
                    TuiState.advance
                        (ServerEvent.Snapshot
                            { snapshot with
                                pendingApprovals = pending
                            })
                        s

                let checkCard (state: TuiState) expected =
                    let entries = state.transcript.Entries
                    Expect.equal entries.Length 3 "one extra card"
                    Expect.equal (List.last entries).id ("approval-" + expected) "current request"

                checkCard waiting waiting.approvalOrder.Head

                let deciding =
                    { waiting with
                        deciding = Set.singleton (s.meta.id, waiting.approvalOrder.Head)
                    }
                    |> TuiState.stream

                checkCard deciding waiting.approvalOrder[1]
            }
            test "snapshots retain FIFO focus and live refresh prunes finished child deltas" {
                use tmp = new TempDir()
                let _, _, s, _, _ = fake tmp

                let ask id =
                    TuiState.advance (ServerEvent.ApprovalRequired(approval id))

                let pending = s |> ask "z" |> ask "m" |> ask "z"

                let child =
                    {
                        name = "active"
                        sessionId = "child"
                        parentId = s.meta.id
                    }

                let live =
                    { snapshot with
                        activeChildren = [ child ]
                        status = SessionStatus.NeedsApproval
                        activeRunId = Some runId
                        pendingApprovals = pending.history.pendingApprovals.Add("a", approval "a")
                    }

                let delta name =
                    TuiState.advance (
                        ServerEvent.Delta(runId, (if name = "root" then s.meta.id else name), name, "text")
                    )

                let restored =
                    pending
                    |> TuiState.focusAgent (Some child.sessionId)
                    |> delta "root"
                    |> delta child.sessionId
                    |> delta "gone"
                    |> TuiState.advance (ServerEvent.Snapshot live)

                Expect.equal restored.approvalOrder [ "z"; "m"; "a" ] "new IDs append once"
                Expect.equal restored.focusedAgent (Some child.sessionId) "continuing snapshot preserves focus"
                Expect.equal (Map.keys restored.streams |> List.ofSeq) [ s.meta.id; child.sessionId ] "still streaming"
                Expect.isEmpty restored.childStreaming "inactive hidden child removed"

                let deciding =
                    { restored with
                        deciding = Set.singleton (s.meta.id, "z")
                    }

                Expect.equal (TuiState.currentApproval deciding) (Some("m", approval "m", false)) "next undecided"

                let shown = TuiState.approvalFrame pending (approval "z")

                let switched =
                    { restored with
                        history =
                            { restored.history with
                                meta = { restored.meta with id = "different" }
                            }
                    }

                Expect.isNone (TuiState.actionable switched (Some shown)) "same ID in a different session"
                Expect.isNone (TuiState.actionable deciding (Some shown)) "next approval awaits its own frame"
                Expect.equal (TuiState.batchIds restored shown (Deny None)) [ "z"; "m" ] "deny excludes new arrivals"

                let next =
                    deciding
                    |> TuiState.advance (ServerEvent.ApprovalResolved "m")
                    |> TuiState.advance (
                        ServerEvent.Snapshot
                            { live with
                                pendingApprovals = Map [ "z", approval "z" ]
                            }
                    )
                    |> TuiState.advance (ServerEvent.ChildStopped child.sessionId)

                Expect.equal next.approvalOrder [ "z" ] "missing and resolved IDs removed"
                Expect.equal (TuiState.currentApproval next) (Some("z", approval "z", true)) "all deciding"
                Expect.equal (Map.keys next.streams |> List.ofSeq) [ s.meta.id ] "child removal prunes streams"

                Expect.isFalse
                    (List.exists (fun (row: TranscriptEntry) -> row.id = "stream-child") next.transcript.Entries)
                    "no stale row"
            }
            test "long MCP names leave visible single and batch shortcuts in narrow frames" {
                use tmp = new TempDir()
                let _, _, state, _, _ = fake tmp
                let runner = AvatarDirectorRunner 120.

                let add key =
                    TuiState.advance (
                        ServerEvent.ApprovalRequired
                            { approval key with
                                toolName = "mcp__" + String.replicate 80 "工具"
                            }
                    )

                let waiting = add "one" state

                for width, s, keys in
                    [
                        3, waiting, [ "[y]"; "[n]" ]
                        7, waiting, [ "[y]"; "[n]" ]
                        8, add "two" waiting, [ "[y]"; "[n]"; "[a]"; "[d]" ]
                        30, add "two" waiting, [ "[y]"; "[n]"; "[a]"; "[d]" ]
                    ] do
                    let root, heading, shown = arrangedApproval runner width width 12 s

                    match heading.Element.Node with
                    | Label(lines, _) ->
                        let text = [ for line in lines -> (List.exactlyOne line).Text ]

                        for row in text do
                            Expect.isLessThanOrEqual (TextWidth.measure row) width "fits"

                        for key in keys do
                            Expect.stringContains (String.concat " " text) key "visible key"
                    | _ -> failtest "heading"

                    let actionable =
                        shown |> Option.bind (TuiView.visibleApproval root) |> TuiState.actionable s

                    Expect.isSome actionable "actionable in committed frame"

                    if keys.Length = 4 then
                        Expect.equal actionable.Value.denyIds [ "one"; "two" ] "batch remains enabled"
            }

            test "an eight-column approval shows the action and reason before enabling decisions" {
                use tmp = new TempDir()
                let _, _, state, _, _ = fake tmp
                let runner = AvatarDirectorRunner 120.

                let layout action =
                    let request =
                        { approval "one" with
                            action = action
                            reason = "  required"
                        }

                    let waiting = TuiState.advance (ServerEvent.ApprovalRequired request) state
                    let root, _, shown = arrangedApproval runner 8 8 12 waiting
                    root, shown |> Option.bind (TuiView.visibleApproval root)

                let action = """{"x":10}"""
                let root, shown = layout action

                let firstRow key =
                    let node = UiLayout.tryFind (fun node -> node.Element.Key = key) root |> Option.get
                    Expect.equal node.Clip.Height 1 "single visible row"
                    node.WrappedRows.Head |> fst |> List.map _.Text |> String.concat ""

                Expect.equal (firstRow "approval-action") action "action on screen"
                Expect.equal (firstRow "approval-reason") "required" "reason on screen"
                Expect.isSome shown "can decide"
                Expect.isNone (layout "  " |> snd) "cannot approve a blank action"
            }

            testCaseTask "approval commands require the originally presented request and session"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let env, client, state, _, _ = fake tmp

                    let waiting =
                        state
                        |> TuiState.advance (ServerEvent.ApprovalRequired(approval "first"))
                        |> TuiState.advance (ServerEvent.ApprovalRequired(approval "second"))

                    let next =
                        { waiting with
                            deciding = Set.singleton (state.meta.id, "first")
                        }

                    let first = TuiState.approvalFrame waiting (approval "first")
                    let second = TuiState.approvalFrame next (approval "second")

                    for line, decision in [ "/approve", Approve; "/deny", Deny None ] do
                        let submitted = TuiState.edit (TextEditor line) next
                        let! effect = dispatch env client submitted line
                        Expect.equal effect (CommandEffect.Decide decision) "command cannot pick a new target"
                        let target = TuiState.presentedApproval submitted
                        Expect.isNone (target None) "no committed frame"
                        Expect.isNone (target (Some first)) "queue moved"
                        Expect.isNone (target (Some { second with sessionId = "other" })) "session changed"
                        Expect.isSome (target (Some second)) "same request with a draft"
                }

            test "approval shortcuts require the full heading, action and any nonempty reason in the final layout" {
                use tmp = new TempDir()
                let _, _, state, _, _ = fake tmp
                let runner = AvatarDirectorRunner 120.

                let actionable width height reason =
                    let request = { approval "one" with reason = reason }
                    let s = TuiState.advance (ServerEvent.ApprovalRequired request) state

                    let root, heading, shown = approvalLayout runner width height s
                    Expect.equal heading.Clip.Height 1 "heading visible"
                    shown |> Option.bind (TuiView.visibleApproval root) |> TuiState.actionable s

                Expect.isNone (actionable 100 2 "") "action clipped"
                Expect.isNone (actionable 100 3 "why") "reason clipped"
                Expect.isSome (actionable 100 3 "") "no reason required"
                Expect.isSome (actionable 100 3 "   ") "whitespace-only reason not required"
                Expect.isNone (actionable 30 10 "why") "width shrank after preparing the heading"
                Expect.isSome (actionable 100 10 "why") "all visible"

                let drafted =
                    TuiState.advance (ServerEvent.ApprovalRequired(approval "drafted")) state
                    |> TuiState.edit (TextEditor "/approve")

                let draftRoot, _, draftShown = approvalLayout runner 100 10 drafted
                let committedDraft = draftShown |> Option.bind (TuiView.visibleApproval draftRoot)

                Expect.isSome
                    (TuiState.presentedApproval drafted committedDraft)
                    "presented approval tracked during draft"

                Expect.isNone
                    (TuiState.actionable drafted committedDraft)
                    "single-key shortcuts still blocked during draft"
            }

            testCaseTask "approval shortcuts use the committed frame even while a newer frame is writing"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let env, client, s, _, _ = fake tmp
                    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                    use first = new ManualResetEventSlim()
                    use third = new ManualResetEventSlim()
                    let events = Channel.CreateBounded<ServerEvent> 8
                    let sent = Channel.CreateBounded<SessionCommand> 8

                    let emit e =
                        Expect.isTrue (events.Writer.TryWrite e) "feed"

                    let next () = sent.Reader.ReadAsync(timeout.Token)
                    let mutable pause = ignore

                    // The virtual screen has changed, but Write has not returned to UiApp yet.
                    let device = TestTerminalDevice(100, 28, afterWrite = fun _ token -> pause token)

                    pause <-
                        fun (token: CancellationToken) ->
                            if device.Contains "[d] Deny 3" then
                                third.Wait token
                            elif device.Contains "echo hello" then
                                first.Wait token

                    let client =
                        { client with
                            subscribe = fun _ _ token -> events.Reader.ReadAllAsync token
                            sendCommand =
                                fun _ cmd _ ->
                                    Expect.isTrue (sent.Writer.TryWrite cmd) "request"
                                    Task.FromResult CommandReply.Accepted
                        }

                    let run =
                        Interactive.runTerminal
                            env.home
                            false
                            {
                                sessionId = s.meta.id
                                noAltScreen = true
                            }
                            client
                            None
                            device
                            timeout.Token

                    try
                        emit (ServerEvent.Snapshot { snapshot with entries = [] })
                        emit (ServerEvent.ApprovalRequired(approval "one"))
                        do! screen device "echo hello"
                        device.Push "y"
                        device.Push "es\r"
                        let! probe = next ()
                        Expect.equal probe (SessionCommand.UserInput("yes", [])) "y before commit stayed in the draft"
                        first.Set()
                        emit (ServerEvent.ApprovalRequired(approval "two"))
                        do! screen device "[a] Approve 2 shell  [d] Deny 2"

                        emit (
                            ServerEvent.ApprovalRequired
                                { approval "three" with
                                    action = "late request"
                                }
                        )

                        do! screen device "[d] Deny 3"
                        device.Push "a"

                        for key in [ "one"; "two" ] do
                            let! decision = next ()
                            Expect.equal decision (SessionCommand.Approve(key, Approve)) "only the committed batch"

                        third.Set()
                        do! screen device "late request"
                        device.Push "/exit\r"
                        let! code = run.WaitAsync timeout.Token
                        Expect.equal code 0 "detached"
                        Expect.equal sent.Reader.Count 0 "no approval of the late request"
                    finally
                        first.Set()
                        third.Set()
                        timeout.Cancel()
                }

            testCaseTask
                "batch approvals start in FIFO order, limit concurrency and reopen only failures with one notice"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let env, client, s, _, _ = fake tmp
                    let keys = [ for i in 32..-1..1 -> $"request-{i}" ]

                    let subscribe _ _ token =
                        let events = Channel.CreateBounded<ServerEvent>(keys.Length + 1)

                        events.Writer.TryWrite(ServerEvent.Snapshot { snapshot with entries = [] })
                        |> ignore

                        for key in keys do
                            events.Writer.TryWrite(ServerEvent.ApprovalRequired(approval key)) |> ignore

                        events.Reader.ReadAllAsync token

                    let requests =
                        Channel.CreateBounded<SessionCommand * int * TaskCompletionSource<CommandReply>> 64

                    let mutable active = 0

                    let send _ command (token: CancellationToken) =
                        task {
                            let reply =
                                TaskCompletionSource<CommandReply>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let count = Interlocked.Increment &active

                            try
                                do! requests.Writer.WriteAsync((command, count, reply), token)
                                return! reply.Task.WaitAsync token
                            finally
                                Interlocked.Decrement &active |> ignore
                        }

                    let device = TestTerminalDevice(100, 28)
                    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                    let next key decision =
                        task {
                            let! command, count, reply = requests.Reader.ReadAsync(timeout.Token)
                            Expect.equal command (SessionCommand.Approve(key, decision)) "FIFO dispatch"
                            Expect.isLessThanOrEqual count 8 "bounded in-flight sends"
                            return reply
                        }

                    let run =
                        Interactive.runTerminal
                            env.home
                            false
                            {
                                sessionId = s.meta.id
                                noAltScreen = true
                            }
                            { client with
                                subscribe = subscribe
                                sendCommand = send
                            }
                            None
                            device
                            timeout.Token

                    try
                        do! screen device "(1/32)"
                        device.Push "a"
                        // Keep seven replies outstanding while the remaining slot drains the queue.
                        let held = ResizeArray<_>()

                        for key in keys do
                            let! reply = next key Approve

                            if held.Count < 7 then
                                held.Add reply
                            elif key = keys[7] then
                                reply.SetResult(CommandReply.Refused "review failed")
                            else
                                reply.SetResult CommandReply.Accepted

                        do! screen device "Deciding"
                        Expect.isFalse (device.Contains "review failed") "wait for the whole batch"
                        held[0].SetException(IOException "review failed")

                        for i in 1 .. held.Count - 1 do
                            held[i].SetResult CommandReply.Accepted

                        do! screen device "2 approvals failed: review failed"
                        Expect.equal (device.Text.Split("review failed", StringSplitOptions.None).Length) 2 "one notice"
                        do! screen device "[d] Deny 2"
                        device.Push "d"

                        for key in [ keys[0]; keys[7] ] do
                            let! reply = next key (Deny None)
                            reply.SetResult CommandReply.Accepted

                        do! screen device "Deciding"
                        device.Push "/exit\r"
                        let! code = run.WaitAsync timeout.Token
                        Expect.equal code 0 "detached"
                        Expect.equal requests.Reader.Count 0 "successful requests still await ApprovalResolved"
                    finally
                        timeout.Cancel()
                }
            testCaseTask
                "UiApp renders Markdown, completes commands, focuses agents, handles single and batch approvals, steers and detaches"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let env, client, s, _, _ = fake tmp
                    tmp.Write "repo/example.fs" "" |> ignore
                    let events = Channel.CreateBounded<ServerEvent> 32
                    let requests = Channel.CreateBounded<SessionCommand> 8

                    let emit event =
                        Expect.isTrue (events.Writer.TryWrite event) "feed"

                    let live =
                        { s.history with
                            activeChildren =
                                [
                                    for name in [ "worker"; "helper" ] ->
                                        {
                                            name = name
                                            sessionId = name + "-id"
                                            parentId = s.meta.id
                                        }
                                ]
                        }

                    let subscribe _ after ct =
                        emit (
                            ServerEvent.Snapshot
                                { live with
                                    entries = List.filter (fun e -> e.seq > after) snapshot.entries
                                }
                        )

                        events.Reader.ReadAllAsync ct

                    let answers =
                        TaskCompletionSource<CommandReply>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let send _ (cmd: SessionCommand) (token: CancellationToken) =
                        requests.Writer.TryWrite cmd |> ignore

                        if cmd.IsApprove then
                            answers.Task.WaitAsync(token)
                        else
                            Task.FromResult CommandReply.Accepted

                    let client =
                        { client with
                            subscribe = subscribe
                            sendCommand = send
                            getHistory = fun _ _ _ -> Task.FromResult live
                        }

                    let device = TestTerminalDevice(100, 28)
                    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 18.)

                    let next () =
                        requests.Reader.ReadAsync(timeout.Token).AsTask().WaitAsync(TimeSpan.FromSeconds 3.)

                    let run =
                        Interactive.runTerminal
                            env.home
                            false
                            {
                                sessionId = s.meta.id
                                noAltScreen = true
                            }
                            client
                            None
                            device
                            timeout.Token

                    try
                        for expected in
                            [
                                "Sample"
                                "abcd1234"
                                "primary"
                                "Original request"
                                "Answer"
                                "let x = 1"
                                "Message Galatea"
                            ] do
                            do! screen device expected

                        device.Push "/ren\t"
                        do! screen device "/rename"
                        device.Push "\u0015@exa\t"
                        do! screen device "@example.fs"

                        emit (
                            ServerEvent.MetadataChanged
                                { s.meta with
                                    title = "Renamed"
                                    readOnly = true
                                }
                        )

                        do! screen device "Renamed"
                        do! screen device "PLAN"

                        emit (ServerEvent.ProcStarted { procId = "p"; launchCommand = "cat" })

                        do! screen device "1 proc"
                        emit (ServerEvent.Delta(runId, "worker-id", "worker", "hidden delta"))
                        emit (ServerEvent.ToolEvent(runId, "helper-id", "helper", ToolEvent.Started call))
                        do! screen device "2 agents"
                        do! screen device "1 streaming"
                        do! screen device "1 tool"
                        Expect.isFalse (device.Contains "hidden delta") "unfocused child hidden"
                        device.Push "\u0015/agents focus worker-id\r"
                        do! screen device "@worker"
                        emit (ServerEvent.Delta(runId, "worker-id", "worker", "focused delta"))
                        do! screen device "focused delta"
                        device.Push "/agents focus off\r"
                        do! screen device "Following root only."
                        Expect.isFalse (device.Contains "focused delta") "stream hidden again"

                        device.Push "\u0015draft"
                        do! screen device "draft"
                        emit (ServerEvent.StatusChanged SessionStatus.Working)
                        emit (ServerEvent.Delta(runId, s.meta.id, "root", "incoming"))
                        do! screen device "incoming"

                        emit (ServerEvent.ApprovalRequired(approval "z"))
                        do! screen device "echo hello"

                        emit (
                            ServerEvent.ApprovalRequired
                                { approval "a" with
                                    action = "second action"
                                }
                        )

                        for expected in
                            [
                                "(1/2)"
                                "Clear draft for shortcuts"
                                "reviewer"
                                "shell"
                                "echo hello"
                                "Needs review"
                                "draft"
                            ] do
                            do! screen device expected

                        let singleOnly () =
                            Expect.isFalse (device.Contains "[a]") "batch approve hidden"
                            Expect.isFalse (device.Contains "[d]") "batch deny hidden"

                        singleOnly ()
                        device.Push "y"
                        do! screen device "drafty"
                        device.Push "n"
                        do! screen device "draftyn"
                        Expect.equal requests.Reader.Count 0 "draft letters never decide"
                        device.Push "\u0015"
                        do! screen device "[a] Approve 2 shell  [d] Deny 2"
                        device.Push "y"
                        let! first = next ()
                        Expect.equal first (SessionCommand.Approve("z", Approve)) "new smaller UUID did not take focus"
                        do! screen device "second action"
                        do! screen device "[n] Deny"
                        singleOnly ()
                        device.Push "d"
                        do! screen device "› d"
                        device.Push "raft"
                        do! screen device "draft"
                        device.Push "\u0015"
                        do! screen device "[n] Deny"
                        device.Push "n"
                        let! second = next ()

                        Expect.equal
                            second
                            (SessionCommand.Approve("a", Deny None))
                            "next approval while first request in flight"

                        do! screen device "Deciding"
                        do! screen device "echo hello"
                        device.Push "draft\r"
                        let! cmd = next ()

                        Expect.equal
                            cmd
                            (SessionCommand.Steer "draft")
                            "all deciding, no duplicate decision or draft edit"

                        answers.SetResult CommandReply.Accepted
                        emit (ServerEvent.ApprovalResolved "a")
                        emit (ServerEvent.ApprovalResolved "z")
                        do! screen device "Working"

                        let show key =
                            emit (
                                ServerEvent.ApprovalRequired
                                    { approval key with
                                        action = $"review {key}"
                                    }
                            )

                            screen device $"review {key}"

                        do! show "original"
                        device.Push "/approve"
                        do! screen device "/approve"
                        emit (ServerEvent.ApprovalResolved "original")
                        do! show "replacement"
                        device.Push "\r"
                        do! screen device "Review the current approval"
                        Expect.isFalse (requests.Reader.TryPeek() |> fst) "no decision on replacement"
                        emit (ServerEvent.ApprovalResolved "replacement")
                        do! screen device "Working"

                        do! show "typo"
                        device.Push "/aprove\r"
                        do! screen device "Unknown command"
                        device.Push "\x7f\x7f\x7f\x7fprove\r"
                        let! recovered = next ()

                        Expect.equal
                            recovered
                            (SessionCommand.Approve("typo", Approve))
                            "typo recovery keeps presented approval"

                        do! screen device "Deciding"
                        emit (ServerEvent.ApprovalResolved "typo")
                        do! screen device "Working"

                        for key, line, decision in [ "allow", "/approve", Approve; "reject", "/deny", Deny None ] do
                            emit (
                                ServerEvent.ApprovalRequired
                                    { approval key with
                                        action = $"slash {key}"
                                    }
                            )

                            do! screen device $"slash {key}"
                            device.Push(line + "\r")
                            let! command = next ()
                            Expect.equal command (SessionCommand.Approve(key, decision)) line
                            do! screen device "Deciding"
                            emit (ServerEvent.ApprovalResolved key)
                            do! screen device "Working"

                        for id, tool in
                            [
                                "first", "shell"
                                "second", "shell"
                                "third", "edit"
                                "fourth", "shell"
                                "fifth", "read"
                            ] do
                            emit (
                                ServerEvent.ApprovalRequired
                                    { approval id with
                                        toolName = tool
                                        action = $"check {id}"
                                    }
                            )

                        do! screen device "(1/5)"
                        do! screen device "[a] Approve 3 shell  [d] Deny 5"
                        device.Push "adapt"
                        do! screen device "adapt"
                        device.Push "a"
                        do! screen device "adapta"
                        device.Push "d"
                        do! screen device "adaptad"
                        device.Push "\u0015"
                        do! screen device "Steer this turn"
                        device.Push "y"
                        let! single = next ()
                        Expect.equal single (SessionCommand.Approve("first", Approve)) "only y answered"
                        do! screen device "check second"
                        device.Push "a"
                        let! a1 = next ()
                        let! a2 = next ()

                        Expect.equal
                            [ a1; a2 ]
                            [
                                SessionCommand.Approve("second", Approve)
                                SessionCommand.Approve("fourth", Approve)
                            ]
                            "approve the remaining shell requests"

                        do! screen device "check third"
                        device.Push "d"
                        let! d1 = next ()
                        let! d2 = next ()

                        Expect.equal
                            [ d1; d2 ]
                            [
                                SessionCommand.Approve("third", Deny None)
                                SessionCommand.Approve("fifth", Deny None)
                            ]
                            "deny every undecided request"

                        do! screen device "Deciding"
                        device.Push "/exit\r"
                        let! code = run.WaitAsync(TimeSpan.FromSeconds 4.)
                        Expect.equal code 0 "detached"
                        Expect.equal requests.Reader.Count 0 "no duplicate decisions"

                        Expect.isFalse
                            (device.Output.Contains("?1049", StringComparison.Ordinal))
                            "no alternate screen control"
                    finally
                        timeout.Cancel()
                }
            testSequenced
            <| testCaseTask "editor submissions re-enter raw mode and wait for fresh approval shortcuts" (fun () ->
                task {
                    use tmp = new TempDir()
                    let env, client, s, _, _ = fake tmp
                    let script = tmp.Write "editor" "#!/bin/sh\nprintf ' edited' >> \"$1\"\n"
                    File.SetUnixFileMode(script, enum<UnixFileMode> 0o700)
                    let previous = Environment.GetEnvironmentVariable "VISUAL"

                    let events = Channel.CreateBounded<ServerEvent> 2

                    let sent =
                        TaskCompletionSource<SessionCommand>(TaskCreationOptions.RunContinuationsAsynchronously)

                    use release = new ManualResetEventSlim()

                    let resumed =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let subscribe _ _ token =
                        events.Writer.TryWrite(ServerEvent.Snapshot { snapshot with entries = [] })
                        |> ignore

                        events.Reader.ReadAllAsync token

                    let mutable pause = ignore
                    let device = TestTerminalDevice(90, 24, afterWrite = fun _ token -> pause token)

                    pause <-
                        fun (token: CancellationToken) ->
                            if device.Starts = 4 && device.Contains "[y] Approve" then
                                resumed.TrySetResult() |> ignore
                                release.Wait token

                    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                    try
                        Environment.SetEnvironmentVariable("VISUAL", script)

                        let run =
                            Interactive.runTerminal
                                env.home
                                false
                                {
                                    sessionId = s.meta.id
                                    noAltScreen = false
                                }
                                { client with
                                    subscribe = subscribe
                                    sendCommand =
                                        fun _ cmd _ ->
                                            sent.TrySetResult cmd |> ignore
                                            Task.FromResult CommandReply.Accepted
                                }
                                None
                                device
                                timeout.Token

                        do! screen device "Message Galatea"

                        for separator, draft in [ "\n", "first"; "\t", "second" ] do
                            let before = device.Starts
                            device.Push $"\u0015\u001b[200~/editor{separator}{draft}\u001b[201~\r"
                            do! screen device (draft + " edited")
                            Expect.equal device.Starts (before + 1) "terminal resumed"

                        Environment.SetEnvironmentVariable("VISUAL", "/bin/true")
                        device.Push "\u0015"
                        events.Writer.TryWrite(ServerEvent.ApprovalRequired(approval "one")) |> ignore
                        do! screen device "[y] Approve"
                        device.Push "\u0005"
                        do! resumed.Task.WaitAsync timeout.Token
                        device.Push "y"
                        device.Push "es\r"
                        let! cmd = sent.Task.WaitAsync timeout.Token
                        Expect.equal cmd (SessionCommand.UserInput("yes", [])) "old frame no longer actionable"
                        release.Set()
                        device.Push "\u0015/exit\r"
                        let! code = run.WaitAsync(timeout.Token)
                        Expect.equal code 0 "exit"
                    finally
                        release.Set()
                        timeout.Cancel()
                        Environment.SetEnvironmentVariable("VISUAL", previous)
                })
            testCaseTask "switching closes the old subscription and scopes pending Ctrl+C to the selected session"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let env, client, s, seen, _ = fake tmp
                    let starts = Channel.CreateBounded<string * CancellationToken> 4
                    let cancels = Channel.CreateBounded<string> 4

                    let held =
                        TaskCompletionSource<CommandReply>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let send id command (token: CancellationToken) =
                        if command = SessionCommand.Cancel && not held.Task.IsCompleted then
                            cancels.Writer.TryWrite id |> ignore
                            held.Task.WaitAsync token
                        else
                            client.sendCommand id command token

                    let subscribe id after token =
                        let channel = Channel.CreateBounded<ServerEvent> 4

                        let history =
                            { snapshot with
                                meta = { snapshot.meta with id = id }
                                status = SessionStatus.Working
                                entries = snapshot.entries |> List.filter (fun e -> e.seq > after)
                            }

                        channel.Writer.TryWrite(ServerEvent.Snapshot history) |> ignore
                        starts.Writer.TryWrite(id, token) |> ignore
                        channel.Reader.ReadAllAsync token

                    let device = TestTerminalDevice(90, 24)
                    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                    let next () =
                        starts.Reader.ReadAsync(timeout.Token).AsTask()

                    let run =
                        Interactive.runTerminal
                            env.home
                            false
                            {
                                sessionId = s.meta.id
                                noAltScreen = false
                            }
                            { client with
                                subscribe = subscribe
                                sendCommand = send
                            }
                            None
                            device
                            timeout.Token

                    try
                        let! first, initial = next ()
                        Expect.equal first s.meta.id "initial subscription"
                        do! screen device "Steer this turn"
                        device.Push "\u0003"
                        let! firstCancel = cancels.Reader.ReadAsync(timeout.Token)
                        Expect.equal firstCancel first "first Ctrl+C"
                        device.Push "/new\r"
                        let! second, created = next ()
                        Expect.equal second "new" "created session"
                        Expect.isTrue initial.IsCancellationRequested "old stream closed"
                        do! screen device "new"
                        do! screen device "Steer this turn"
                        device.Push "\u0003"
                        let! secondCancel = cancels.Reader.ReadAsync(timeout.Token)
                        Expect.equal secondCancel second "second session not blocked"
                        held.SetResult CommandReply.Accepted
                        device.Push "/resume abc\r"
                        let! third, resumed = next ()
                        Expect.equal third first "resumed by prefix"
                        Expect.isTrue created.IsCancellationRequested "second stream closed"
                        do! screen device "abcd1234"
                        device.Push "/exit stop\r"
                        let! result = run.WaitAsync(timeout.Token)
                        Expect.equal result 0 "clean exit"
                        Expect.isTrue resumed.IsCancellationRequested "all closed"
                        Expect.equal (List.ofSeq seen) [ first, SessionCommand.Cancel ] "only selected session stopped"
                        Expect.stringContains device.Output "?1049h" "alternate screen entered"
                        Expect.stringContains device.Output "?1049l" "alternate screen restored"
                    finally
                        timeout.Cancel()
                }
            testCaseTask "companion backdrop uses a real pack and leaves a narrow terminal text-only"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let _, _, s, _, _ = fake tmp
                    let dir = Path.Combine(AppContext.BaseDirectory, "Golden", "companion")

                    let prefs =
                        { s.prefs with
                            avatarMode = AvatarMode.Companion
                            avatarPack = Some dir
                        }

                    let pack = TuiPreferences.companion tmp.Root s.meta.model prefs ct |> ok
                    use view = new CompanionView(ignore)
                    let stage = Backdrop.Companion(view, pack)
                    let runner = AvatarDirectorRunner 120.

                    let frame size =
                        TuiView.frame
                            stage
                            runner
                            TerminalCapabilities.Unknown
                            TerminalTheme.avatarPalette
                            size
                            s
                            None
                            ignore
                        |> snd

                    let wide = frame (struct (100, 30))
                    do! view.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds 5.)
                    Expect.isNone (view.BeforeFrame()) "decoded frame"

                    let isLayered (frame: UiFrame) =
                        match frame.Element.Node with
                        | Layers _ -> true
                        | _ -> false

                    Expect.isTrue (isLayered wide) "backdrop"
                    Expect.isFalse (isLayered (frame (struct (40, 12)))) "text fallback"
                }
            testCaseTask "SSE catch-up resumes from last commit, reloads hidden rewind and recovers approvals"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let _, client, s, _, _ = fake tmp
                    let cursors = ResizeArray<int64>()
                    use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                    let subscribe _ after ct =
                        cursors.Add after
                        let events = Channel.CreateBounded<ServerEvent> 4
                        let emit event = events.Writer.TryWrite event |> ignore

                        match cursors.Count with
                        | 1 ->
                            emit (ServerEvent.Snapshot { snapshot with entries = [] })
                            emit (ServerEvent.EntryCommitted(entry 3L (reply "lost on rewind")))
                        | 2 ->
                            emit (
                                ServerEvent.Snapshot
                                    { snapshot with
                                        entries = []
                                        snapshotSeq = 4L
                                    }
                            )
                        | _ ->
                            emit (
                                ServerEvent.Snapshot
                                    { snapshot with
                                        snapshotSeq = 4L
                                        meta = { s.meta with title = "restored" }
                                        activeChildren =
                                            [
                                                {
                                                    name = "worker"
                                                    sessionId = "child"
                                                    parentId = s.meta.id
                                                }
                                            ]
                                        activeProcs = [ { procId = "p"; launchCommand = "cat" } ]
                                        latestNote = Some "recovered"
                                        pendingApprovals = Map [ "x", approval "x" ]
                                    }
                            )

                        events.Writer.Complete()
                        events.Reader.ReadAllAsync ct

                    let mutable state = s

                    let post change =
                        state <- change state

                        if state.history.snapshotSeq = 4L then
                            stop.Cancel()

                        Task.FromResult true

                    do! Interactive.pump { client with subscribe = subscribe } s.meta.id 2L post stop.Token
                    Expect.equal (List.ofSeq cursors) [ 2L; 3L; 0L ] "afterSeq on disconnect"
                    Expect.equal state.history.entries snapshot.entries "no stale tail"
                    Expect.isTrue (state.history.pendingApprovals.ContainsKey "x") "restored question"
                    Expect.equal state.meta.title "restored" "metadata"
                    Expect.equal state.history.latestNote (Some "recovered") "note"

                    Expect.equal
                        (state.history.activeChildren.Length, state.history.activeProcs.Length)
                        (1, 1)
                        "live lists"
                }
            testCaseTask "pump follows live state while working and idle without polling history"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let _, client, s, _, _ = fake tmp
                    use stop = new CancellationTokenSource(TimeSpan.FromSeconds 6.)
                    let events = Channel.CreateBounded<ServerEvent> 8

                    let emit event =
                        Expect.isTrue (events.Writer.TryWrite event) "queued"

                    let mutable reads = 0

                    let client =
                        { client with
                            subscribe = fun _ _ token -> events.Reader.ReadAllAsync token
                            getHistory =
                                fun _ _ _ ->
                                    Interlocked.Increment(&reads) |> ignore
                                    Task.FromResult snapshot
                        }

                    let meta =
                        { s.meta with
                            title = "changed"
                            readOnly = true
                        }

                    let child =
                        {
                            name = "worker"
                            sessionId = "worker-id"
                            parentId = meta.id
                        }

                    let proc =
                        {
                            procId = "proc"
                            launchCommand = "cat"
                        }

                    let ready =
                        TaskCompletionSource<TuiState>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let mutable state = s

                    let post change =
                        state <- change state

                        if state.history.activeProcs = [ proc ] then
                            ready.TrySetResult state |> ignore

                        if state.history.snapshotSeq = 4L then
                            stop.Cancel()

                        Task.FromResult true

                    emit (
                        ServerEvent.Snapshot
                            { s.history with
                                entries = []
                                status = SessionStatus.Working
                            }
                    )

                    emit (ServerEvent.MetadataChanged meta)
                    emit (ServerEvent.ChildStarted child)
                    emit (ServerEvent.ProcStarted proc)
                    let work = Interactive.pump client meta.id 2L post stop.Token
                    let! live = ready.Task.WaitAsync stop.Token
                    Expect.equal live.meta meta "title and mode"
                    Expect.equal live.history.activeChildren [ child ] "children"
                    do! Task.Delay(1100, stop.Token)
                    emit (ServerEvent.ChildStopped child.sessionId)
                    emit (ServerEvent.StatusChanged SessionStatus.Idle)
                    emit (ServerEvent.ProcStopped proc.procId)

                    let note =
                        { call with
                            name = "note"
                            args = """{"content":"updated"}"""
                        }

                    emit (
                        ServerEvent.EntryCommitted(
                            entry 3L (Event.ModelTurn(TurnContent.ToolCalls [ TurnBlock.Call note ], None))
                        )
                    )

                    emit (ServerEvent.EntryCommitted(entry 4L (Event.ToolResult result)))
                    do! work
                    Expect.equal reads 0 "no history requests"
                    Expect.isEmpty state.history.activeProcs "process exited after idle"
                    Expect.equal state.history.latestNote (Some "updated") "note projected"

                    let commit n event =
                        TuiState.advance (ServerEvent.EntryCommitted(entry n event))

                    let compacted = commit 5L (Event.Compaction(4L, "summary", None)) state
                    Expect.isNone compacted.history.latestNote "compaction"
                    let restored = commit 6L (Event.Rewind 4L) compacted
                    Expect.equal restored.history.latestNote (Some "updated") "rewind restores note"
                }
            testSequenced
            <| testCaseTask
                "line input resumes after idle and approval disconnects and reloads a hidden rewind"
                (fun () ->
                    task {
                        use tmp = new TempDir()
                        let _, client, s, commands, _ = fake tmp
                        let cursors = ResizeArray<int64>()

                        let subscribe _ after token =
                            cursors.Add after
                            let events = Channel.CreateBounded<ServerEvent> 5
                            let emit event = events.Writer.TryWrite event |> ignore

                            match cursors.Count with
                            | 1 ->
                                emit (ServerEvent.Snapshot snapshot)
                                emit (ServerEvent.EntryCommitted(entry 3L (Event.Input(User, "prompt", []))))
                                emit (ServerEvent.Delta(runId, s.meta.id, "renamed", "root-"))
                                emit (ServerEvent.Delta(runId, "worker-id", "root", "hidden-child"))
                                emit (ServerEvent.Delta(runId, s.meta.id, "root", "answer"))
                            | 2 ->
                                emit (
                                    ServerEvent.Snapshot
                                        { snapshot with
                                            entries = []
                                            snapshotSeq = 3L
                                            status = SessionStatus.NeedsApproval
                                            pendingApprovals = Map [ "q", approval "q" ]
                                        }
                                )

                                emit (ServerEvent.Delta(runId, "worker-id", "root", "hidden-child"))
                                emit (completed "final root answer")
                            | 3 ->
                                emit (
                                    ServerEvent.Snapshot
                                        { snapshot with
                                            entries = []
                                            snapshotSeq = 4L
                                        }
                                )
                            | _ -> emit (ServerEvent.Snapshot { snapshot with snapshotSeq = 4L })

                            events.Writer.Complete()
                            events.Reader.ReadAllAsync token

                        let originalIn, originalOut, originalErr = Console.In, Console.Out, Console.Error
                        use input = new StringReader("prompt\ny\n/exit\n")
                        use output = new StringWriter()
                        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                        try
                            Console.SetIn input
                            Console.SetOut output
                            Console.SetError output

                            let! code =
                                Interactive.runLines
                                    {
                                        sessionId = s.meta.id
                                        noAltScreen = true
                                    }
                                    { client with subscribe = subscribe }
                                    timeout.Token

                            Expect.equal code 0 "detached"
                        finally
                            Console.SetIn originalIn
                            Console.SetOut originalOut
                            Console.SetError originalErr

                        Expect.equal (List.ofSeq cursors) [ 0L; 3L; 3L; 0L ] "resume, then full reload"

                        Expect.equal
                            (List.ofSeq commands)
                            [
                                s.meta.id, SessionCommand.UserInput("prompt", [])
                                s.meta.id, SessionCommand.Approve("q", Approve)
                            ]
                            "no command replay"

                        let text = output.ToString()
                        Expect.stringContains text "History changed" "visible rewind"
                        Expect.stringContains text "root-answer" "root stream is contiguous"
                        Expect.stringContains text "final root answer" "child deltas do not suppress the final answer"

                        Expect.isFalse
                            (text.Contains("hidden-child", StringComparison.Ordinal))
                            "line mode hides child deltas"
                    })
        ]

let private active =
    testCaseTask "live notice keeps provenance and child controls use the active session over HTTP"
    <| fun () ->
        task {
            use tmp = new TempDir()
            let listener, url = LoopbackHttp.listenHttp ()
            use provider = listener
            let home = tmp.Dir "home"
            use engine = new SessionEngine(home, ServerTests.config url)
            use! _host = Host.StartAsync(home, engine, binaryHash = "tui")
            use connection = Client.connectUnix home
            let client = connection.engine
            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
            let token = timeout.Token
            let! session = client.createSession (ServerTests.create (tmp.Dir "repo")) token
            let id = session.meta.id

            let send target cmd =
                task {
                    let! response = client.sendCommand target cmd token

                    if cmd.IsUserInput then
                        Expect.isTrue response.IsStarted "started"
                    else
                        Expect.equal response CommandReply.Accepted "accepted"
                }

            do! send id (SessionCommand.UserInput("original", []))
            let! request = ProviderFixture.accept provider
            let! _ = ProviderFixture.readBody request
            do! send id (SessionCommand.NoticeInput "untrusted")
            ProviderFixture.reply request 200 "text/event-stream" (ServerTests.answer "first")

            let spawn = "agent", """{"op":"spawn","name":"worker","task":"child job"}"""
            let wait = "agent", """{"op":"wait","mode":"all"}"""
            let! body = ServerTests.exchange provider (ServerTests.calls [ spawn; wait ])
            Expect.stringContains body "untrusted" "notice consumed during turn"
            let! childRequest = ProviderFixture.accept provider
            let! _ = ProviderFixture.readBody childRequest
            let! h = client.getHistory id 0L token

            let inputs =
                h.entries
                |> List.choose (fun e ->
                    match e.event with
                    | Event.Input(source, text, _) -> Some(source, text)
                    | _ -> None)

            Expect.equal inputs [ User, "original"; InputSource.Notice, "untrusted" ] "only the original is user intent"
            let child = h.activeChildren.Head
            do! send child.sessionId (SessionCommand.Steer "nudge")
            ProviderFixture.reply childRequest 200 "text/event-stream" (ServerTests.answer "worker")
            let! guided = ServerTests.exchange provider (ServerTests.calls [ ServerTests.shell ])
            Expect.stringContains guided "nudge" "guidance reached child"

            let waiting cancellation =
                task {
                    let! history = client.getHistory id 0L cancellation
                    return not history.pendingApprovals.IsEmpty
                }

            do! TestSupport.waitUntil ServerTests.limit waiting "expected a pending child approval"
            do! send child.sessionId SessionCommand.Cancel
            let! parent = ServerTests.exchange provider (ServerTests.answer "done")
            Expect.stringContains parent "Cancelled" "child stopped"
            let! final = ServerTests.idle client id
            Expect.isEmpty final.activeChildren "no child left running"
            Expect.isEmpty final.pendingApprovals "approval released"
        }

let private pty =
    testCase "inline PTY opens composer and exits with restored terminal modes"
    <| fun () ->
        use tmp = new TempDir()
        let master, slave = UnixPty.openPty ()

        try
            let exe = Path.Combine(AppContext.BaseDirectory, "galatea")

            let variables =
                (UnixPty.environment ()).Add("GALATEA_HOME", tmp.Dir "home").Add("TERM", "xterm-256color")

            let pid =
                UnixPty.spawn
                    master
                    slave
                    [ 0; 1; 2 ]
                    (Some tmp.Root)
                    true
                    [ exe; "--no-daemon"; "--no-alt-screen" ]
                    variables

            let mutable reaped = false

            try
                let output = StringBuilder()
                let fds = [| PollDescriptor(Descriptor = master, Events = 1s) |]
                let buffer = Array.zeroCreate<byte> 8192
                let timer = Stopwatch.StartNew()
                let mutable sent = false
                let mutable status = 0

                while not reaped && timer.Elapsed < TimeSpan.FromSeconds 12. do
                    if Libc.poll (fds, 50) > 0 then
                        let count =
                            UnixPty.retryInterrupted (fun () -> Libc.read (master, buffer, unativeint buffer.Length))

                        if count > 0n then
                            output.Append(Encoding.UTF8.GetString(buffer, 0, int count)) |> ignore

                    if
                        not sent
                        && output.ToString().Contains("Message Galatea", StringComparison.Ordinal)
                    then
                        let send = bytes "/exit\r"

                        Expect.equal
                            (UnixPty.retryInterrupted (fun () -> Libc.writeBytes (master, send, unativeint send.Length)))
                            (nativeint send.Length)
                            "exit"

                        sent <- true

                    reaped <- UnixPty.waitpid (pid, &status, 1) = pid

                let text = output.ToString()
                Expect.isTrue sent text
                Expect.isTrue reaped "timely exit"
                Expect.equal status 0 "exit code"
                Expect.isFalse (text.Contains("?1049", StringComparison.Ordinal)) "inline"
                Expect.stringContains text "?2004l" "restored bracketed paste"
            finally
                if not reaped then
                    UnixPty.kill (pid, 9) |> ignore
                    let mutable status = 0
                    UnixPty.waitpid (pid, &status, 0) |> ignore
        finally
            Libc.close slave |> ignore
            Libc.close master |> ignore

let tests =
    testList "tui" [ commands; views; testList "integration" [ active; pty ] ]
