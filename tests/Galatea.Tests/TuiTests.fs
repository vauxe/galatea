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

let private entry n event = { seq = n; event = event }

let private reply text =
    Event.ModelTurn(TurnContent.FinalText [ ContentBlock.Text text ], None)

let private snapshot =
    {
        status = SessionStatus.Idle
        pendingApprovals = Map.empty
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

let private fake (tmp: TempDir) =
    let session = root (tmp.Dir "repo")

    let env =
        {
            home = tmp.Dir "home"
            remote = false
            copy = fun _ _ -> Task.FromResult(Ok ClipboardDelivery.Terminal)
            edit = fun (draft, _) _ -> Task.FromResult(Ok(draft + " edited"))
            ask = fun _ fallback _ -> Task.FromResult fallback
        }

    let commands = ResizeArray<_>()
    let schedules = ResizeArray<_>()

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
            getBoard = fun _ _ _ -> Task.FromResult []
            getHistory = fun _ _ _ -> Task.FromResult snapshot
            sendCommand =
                fun id cmd _ ->
                    commands.Add(id, cmd)

                    Task.FromResult(
                        match cmd with
                        | SessionCommand.Fork _ -> CommandReply.Forked session
                        | SessionCommand.Btw _ -> CommandReply.Answer "Ephemeral"
                        | _ -> CommandReply.Accepted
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
            manageSchedules =
                fun op _ ->
                    schedules.Add op
                    Task.FromResult(ScheduleReply.Entries [])
        }

    env, client, TuiState.create session.meta snapshot TuiPreferences.defaults, commands, schedules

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
            testCaseTask "board commands, broadcast alias, receipts and live transcript stay outside history"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let env, client, s, seen, _ = fake tmp
                    let! empty = dispatch env client s "/board"
                    let panel = fun body -> CommandEffect.Panel(TranscriptKind.Notice, "Board", body)
                    Expect.equal empty (panel "No board posts.") "empty"

                    let post =
                        {
                            seq = 9L
                            ts = DateTimeOffset.UnixEpoch
                            rootSeq = 2L
                            author = "user"
                            mentions = [ "a"; "b" ]
                            text = "Switch pagination"
                        }

                    let client =
                        { client with
                            getBoard =
                                fun id after _ ->
                                    Expect.equal (id, after) (s.meta.id, 0L) "whole active board"
                                    Task.FromResult [ post ]
                            sendCommand =
                                fun id command _ ->
                                    seen.Add(id, command)
                                    Task.FromResult(CommandReply.BoardPosted(post, [ "a" ], [ "b" ]))
                        }

                    let run = dispatch env client s
                    let! loaded = run "/board"
                    Expect.equal loaded (panel "Board #9 · user -> @a @b\nSwitch pagination") "board view"

                    for line, names, text in
                        [
                            "/board @all Use camelCase", [ "all" ], "Use camelCase"
                            "/board @a\t@b  Switch pagination", [ "a"; "b" ], "Switch pagination"
                            "/board Note without mentions @a", [], "Note without mentions @a"
                            "/agents steer all Keep\nthis", [ "all" ], "Keep\nthis"
                        ] do
                        let! result = run line
                        Expect.equal result (CommandEffect.Info "Board #9 · notified a · offline b") line
                        Expect.equal (Seq.last seen) (s.meta.id, SessionCommand.BoardPost(names, text)) line

                    Expect.stringContains SlashCommands.help "/board [@all|@name ...] [text]" "help"
                    Expect.stringContains SlashCommands.help "/agents steer <name|all> <message>" "alias"
                    let updated = TuiState.advance (ServerEvent.BoardPosted post) s
                    Expect.equal updated.history s.history "no commit or cursor change"
                    let anchor, row = List.exactlyOne updated.notices
                    Expect.equal (anchor, row.kind, row.text) (2L, TranscriptKind.Notice, post.text) "notice"
                    Expect.stringContains (snd row.summary.parts.Head) "Board #9 · user -> @a @b" "heading"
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

                    for line in [ "/fork 1"; "/rewind 3"; "/fork oops"; "/resume nope" ] do
                        let! result = SlashCommands.dispatch env client s line ct
                        Expect.isError result line

                    for line in [ "/rewind 2"; "/rename Updated name"; "/compact"; "/compact racing tasks" ] do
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
                        (List.map SessionCommand.UpdateSettings expected)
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
                            notifyAt = None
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
                            "/avatar pmx"
                            "/avatar off"
                        ] do
                        let! result = run line
                        Expect.isTrue result.IsPreferences line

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

                    let s = TuiState.create root.meta snapshot TuiPreferences.defaults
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
        approvalId = key
        sessionId = "abcd1234"
        callId = "call"
        agentName = "reviewer"
        toolName = "shell"
        action = "echo hello"
        reason = "Needs review"
    }

let private screen (device: TestTerminalDevice) text =
    task {
        let! shown =
            TestSupport.TestWait.Until((fun () -> device.Contains text), TimeSpan.FromSeconds 4.)

        if not shown then
            failtestf "No %s in:\n%s" text device.Text
    }

let private views =
    testList
        "unit.views"
        [
            test "stream projection, tool pairing, director and rewind" {
                use tmp = new TempDir()
                let _, _, s, _, _ = fake tmp
                let step = TuiState.advance
                let working = step (ServerEvent.StatusChanged SessionStatus.Working) s
                let typing = step (ServerEvent.Delta("root", "streaming")) working
                Expect.isTrue (typing.director.IsThinking && typing.director.IsStreaming) "active"
                Expect.equal (List.last typing.transcript.Entries).text "streaming" "delta"

                let call: ToolCall =
                    {
                        id = "tool"
                        name = "read"
                        args = "args"
                    }

                let turn = Event.ModelTurn(TurnContent.ToolCalls [ TurnBlock.Call call ], None)

                let tools =
                    typing
                    |> step (ServerEvent.EntryCommitted(entry 3L turn))
                    |> step (ServerEvent.ToolEvent("root", ToolEvent.Started call))

                Expect.isTrue tools.director.IsRunningTool "running tool"
                Expect.equal tools.transcript.Entries.Length 3 "one tool, stream replaced"
                let waiting = step (ServerEvent.ApprovalRequired(approval "one")) tools
                Expect.isTrue waiting.director.HasQuestion "question"

                let result =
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

                let committed =
                    waiting
                    |> step (ServerEvent.ApprovalResolved "one")
                    |> step (ServerEvent.EntryCommitted(entry 4L (Event.ToolResult result)))

                Expect.isEmpty committed.tools "commit retires the live root call"
                Expect.equal committed.transcript.Entries.Length 3 "no duplicate tool row before Finished"

                let doneState =
                    committed
                    |> step (ServerEvent.ToolEvent("root", ToolEvent.Finished result))
                    |> step (ServerEvent.Completed(Outcome.Finished "ok"))

                Expect.equal doneState.director.CompletedTurnRevision 1 "completed"
                let card = List.last doneState.transcript.Entries
                Expect.stringContains card.text "contents" "output"
                Expect.equal (snd card.summary.parts.Head) "read" "tool name retained after completion"

                let rewound =
                    step (ServerEvent.EntryCommitted(entry 5L (Event.Rewind 2L))) doneState

                Expect.equal rewound.history.entries s.history.entries "active path only"
                Expect.equal rewound.history.snapshotSeq 5L "watermark remains monotonic"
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
                        pendingApprovals = pending.history.pendingApprovals.Add("a", approval "a")
                    }

                let delta name =
                    TuiState.advance (ServerEvent.Delta(name, "text"))

                let restored =
                    pending
                    |> delta "root"
                    |> delta "active"
                    |> delta "gone"
                    |> TuiState.advance (ServerEvent.Snapshot live)

                Expect.equal restored.approvalOrder [ "z"; "m"; "a" ] "new IDs append once"
                Expect.equal (Map.keys restored.streams |> List.ofSeq) [ "active"; "root" ] "still streaming"

                let deciding =
                    { restored with
                        deciding = Set.singleton (s.meta.id, "z")
                    }

                Expect.equal (TuiState.currentApproval deciding) (Some("m", approval "m", false)) "next undecided"

                let next =
                    deciding
                    |> TuiState.advance (ServerEvent.ApprovalResolved "m")
                    |> TuiState.advance (
                        ServerEvent.Snapshot
                            { live with
                                pendingApprovals = Map [ "z", approval "z" ]
                            }
                    )
                    |> TuiState.updateLive { live with activeChildren = [] }

                Expect.equal next.approvalOrder [ "z" ] "missing and resolved IDs removed"
                Expect.equal (TuiState.currentApproval next) (Some("z", approval "z", true)) "all deciding"
                Expect.equal (Map.keys next.streams |> List.ofSeq) [ "root" ] "poll prunes child"

                Expect.isFalse
                    (List.exists (fun (row: TranscriptEntry) -> row.id = "stream-active") next.transcript.Entries)
                    "no stale row"
            }
            testCaseTask
                "UiApp renders Markdown, completes files and commands, approves and denies without editing, steers and detaches inline"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let env, client, s, _, _ = fake tmp
                    tmp.Write "repo/example.fs" "" |> ignore
                    let events = Channel.CreateBounded<ServerEvent> 32
                    let requests = Channel.CreateBounded<SessionCommand> 8

                    let emit event =
                        Expect.isTrue (events.Writer.TryWrite event) "feed"

                    let subscribe _ after ct =
                        emit (
                            ServerEvent.Snapshot
                                { snapshot with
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
                        device.Push "\u0015draft"
                        do! screen device "draft"
                        emit (ServerEvent.StatusChanged SessionStatus.Working)
                        emit (ServerEvent.Delta("root", "incoming"))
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
                                "[y] Approve"
                                "[n] Deny"
                                "reviewer"
                                "shell"
                                "echo hello"
                                "Needs review"
                                "draft"
                            ] do
                            do! screen device expected

                        device.Push "y"
                        let! first = next ()
                        Expect.equal first (SessionCommand.Approve("z", Approve)) "new smaller UUID did not take focus"
                        do! screen device "second action"
                        device.Push "n"
                        let! second = next ()

                        Expect.equal
                            second
                            (SessionCommand.Approve("a", Deny None))
                            "next approval while first request in flight"

                        do! screen device "Deciding"
                        do! screen device "echo hello"
                        device.Push "y\r"
                        let! cmd = next ()

                        Expect.equal
                            cmd
                            (SessionCommand.Steer "draft")
                            "all deciding, no duplicate decision or draft edit"

                        answers.SetResult CommandReply.Accepted
                        emit (ServerEvent.ApprovalResolved "a")
                        emit (ServerEvent.ApprovalResolved "z")
                        do! screen device "Working"

                        do! screen device "Steer this turn"
                        device.Push "/exit\r"
                        let! code = run.WaitAsync(TimeSpan.FromSeconds 4.)
                        Expect.equal code 0 "detached"

                        Expect.isFalse
                            (device.Output.Contains("?1049", StringComparison.Ordinal))
                            "no alternate screen control"
                    finally
                        timeout.Cancel()
                }
            testSequenced
            <| testCaseTask "multiline and tab editor submissions suspend and re-enter raw mode" (fun () ->
                task {
                    use tmp = new TempDir()
                    let env, client, s, _, _ = fake tmp
                    let script = tmp.Write "editor" "#!/bin/sh\nprintf ' edited' >> \"$1\"\n"
                    File.SetUnixFileMode(script, enum<UnixFileMode> 0o700)
                    let previous = Environment.GetEnvironmentVariable "VISUAL"

                    let subscribe _ _ token =
                        let events = Channel.CreateBounded<ServerEvent> 1

                        events.Writer.TryWrite(ServerEvent.Snapshot { snapshot with entries = [] })
                        |> ignore

                        events.Reader.ReadAllAsync token

                    let device = TestTerminalDevice(90, 24)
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
                                { client with subscribe = subscribe }
                                device
                                timeout.Token

                        do! screen device "Message Galatea"

                        for separator, draft in [ "\n", "first"; "\t", "second" ] do
                            let before = device.Starts
                            device.Push $"\u0015\u001b[200~/editor{separator}{draft}\u001b[201~\r"
                            do! screen device (draft + " edited")
                            Expect.equal device.Starts (before + 1) "terminal resumed"

                        device.Push "\u0015/exit\r"
                        let! code = run.WaitAsync(timeout.Token)
                        Expect.equal code 0 "exit"
                    finally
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
                }
            testCaseTask
                "pump keeps SSE alive across timed polls, drains a late read fault on poll error and cancels cleanly"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let _, client, s, _, _ = fake tmp
                    use stop = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
                    let ready = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                    let polls = ResizeArray<int64 * int>()
                    let disposals = ResizeArray<bool * int>()
                    let mutable subscribed = 0
                    let mutable reading = 0

                    let subscribe _ _ (token: CancellationToken) =
                        subscribed <- subscribed + 1
                        let attempt = subscribed
                        let mutable moves = 0

                        let mutable current =
                            ServerEvent.Snapshot
                                { snapshot with
                                    entries = []
                                    status = SessionStatus.Working
                                }

                        let wait () =
                            task {
                                Interlocked.Increment(&reading) |> ignore

                                try
                                    if attempt = 3 then
                                        ready.TrySetResult() |> ignore

                                    try
                                        do! Task.Delay(Timeout.Infinite, token)
                                        return false
                                    with :? OperationCanceledException ->
                                        do! Task.Yield()

                                        if attempt = 2 then
                                            return raise (IOException "late read failure")
                                        else
                                            return raise (OperationCanceledException token)
                                finally
                                    Interlocked.Decrement(&reading) |> ignore
                            }

                        { new IAsyncEnumerable<ServerEvent> with
                            member _.GetAsyncEnumerator _ =
                                { new IAsyncEnumerator<ServerEvent> with
                                    member _.Current = current

                                    member _.MoveNextAsync() =
                                        moves <- moves + 1

                                        match moves with
                                        | 1 -> ValueTask<bool>(true)
                                        | 2 when attempt = 1 ->
                                            current <- ServerEvent.StatusChanged SessionStatus.Idle
                                            ValueTask<bool>(true)
                                        | _ -> ValueTask<bool>(wait ())

                                    member _.DisposeAsync() =
                                        disposals.Add(token.IsCancellationRequested, Volatile.Read(&reading))
                                        ValueTask()
                                }
                        }

                    let mutable pollCalls = 0

                    let getHistory _ after _ =
                        pollCalls <- pollCalls + 1
                        polls.Add(after, Volatile.Read(&reading))

                        if pollCalls = 2 then
                            Task.FromResult
                                { snapshot with
                                    entries = []
                                    status = SessionStatus.Working
                                }
                        else
                            Task.FromException<HistorySnapshot>(IOException "poll failed")

                    let mutable state = s

                    let post change =
                        state <- change state
                        Task.FromResult true

                    let run =
                        Interactive.pump
                            { client with
                                subscribe = subscribe
                                getHistory = getHistory
                            }
                            s.meta.id
                            2L
                            post
                            stop.Token

                    do! ready.Task.WaitAsync(stop.Token)
                    stop.Cancel()
                    do! run.WaitAsync(TimeSpan.FromSeconds 2.)

                    Expect.equal
                        (List.ofSeq polls)
                        [ Int64.MaxValue, 0; Int64.MaxValue, 1; Int64.MaxValue, 1 ]
                        "forced poll precedes read; timed polls keep the single SSE read alive"

                    Expect.equal
                        (List.ofSeq disposals)
                        (List.replicate 3 (true, 0))
                        "all pending reads settled before disposal"

                    Expect.isTrue state.director.Connected "recovered from poll errors"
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
                            let events = Channel.CreateBounded<ServerEvent> 3
                            let emit event = events.Writer.TryWrite event |> ignore

                            match cursors.Count with
                            | 1 ->
                                emit (ServerEvent.Snapshot snapshot)
                                emit (ServerEvent.EntryCommitted(entry 3L (Event.Input(User, "prompt", []))))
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

                        Expect.stringContains (output.ToString()) "History changed" "visible rewind"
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
            let client = Client.connectUnix home
            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
            let token = timeout.Token
            let! session = client.createSession (ServerTests.create (tmp.Dir "repo")) token
            let id = session.meta.id

            let send target cmd =
                task {
                    let! response = client.sendCommand target cmd token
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
