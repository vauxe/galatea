namespace Galatea.Tui

open System
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open Galatea
open Galatea.Core
open Galatea.Engine
open Galatea.Server
open Galatea.Terminal

[<RequireQualifiedAccess>]
type internal CommandEffect =
    | Sent
    | Info of string
    | Panel of TranscriptKind * title: string * body: string
    | Switch of HistorySnapshot
    | Preferences of TuiPreferences
    | Search of string
    | FocusAgent of SessionId option
    | Draft of string
    | Paste of string
    | Attach of MediaRef
    | Exit

[<NoEquality; NoComparison>]
type internal LocalActions =
    {
        home: string
        remote: bool
        manageSchedules: (ScheduleOp -> CancellationToken -> Task<ScheduleReply>) option
        copy: string -> CancellationToken -> Task<Result<ClipboardDelivery, string>>
        edit: string * string -> CancellationToken -> Task<Result<string, string>>
        ask: string -> string -> CancellationToken -> Task<string>
    }

module internal SlashCommands =
    let private agentsUsage =
        "/agents [filter] [page] | steer <target|all> <message> | kill <target> | focus <target|off> | stop <id>"

    let private sections =
        [
            "Sessions", "/new /clear /resume [id] /fork [seq] /rewind [seq] /rename title /exit [stop] /quit"
            "Settings",
            "/plan [on|off] /compact [focus] /model [name] /autonomy [auto|full|ask] /add-dir [--ro] path /config /setup"
            "Inspect", "/status /context /note /memory /diff /search query /procs [kill id]"
            "Agents", agentsUsage + "\n         target = child name or session ID prefix"
            "Board", "/board [@all|@name ...] [text]"
            "Schedules",
            "/schedules [list | add --id id --once time prompt | add --id id --cron \"expr\" prompt | remove id | run id]"
            "Compose", "/btw question /review [focus] /editor /copy /paste [image] /<skill-name> [args]"
            "Display", "/theme [id] /avatar [off|companion [pack]|3d|auto|cells|sixel|kitty|path] /help"
        ]

    let help =
        String.concat
            "\n"
            [
                for name, commands in sections do
                    yield name + "   " + commands
                yield "Enter send or steer · Shift/Alt+Enter newline · Tab complete / or @path · ↑↓ select"
                yield "PgUp/PgDn, Ctrl+↑↓ or wheel scroll · y/n approve or deny · Ctrl+E editor · Ctrl+V paste"
                yield "With multiple approvals and an empty draft, a approves the current tool type and d denies all."
                yield "!cmd local shell · !share or Ctrl+S toggle sharing · Ctrl+C cancel, clear, twice to exit"
            ]

    let private names =
        sections
        |> List.collect (fun (_, s) -> s.Split(' ') |> Array.toList)
        |> List.filter (fun t -> t.StartsWith("/", StringComparison.Ordinal) && t <> "/<skill-name>")

    let private separators = [| ' '; '\t'; '\n'; '\r' |]

    let private split (text: string) =
        let i = text.IndexOfAny separators

        if i < 0 then
            text, ""
        else
            text[.. i - 1], text[i + 1 ..].TrimStart()

    let private boardPost (args: string) =
        let names = ResizeArray<string>()
        let mutable i = 0

        while i < args.Length && args[i] = '@' do
            let start = i + 1

            while i < args.Length && not (Char.IsWhiteSpace args[i]) do
                i <- i + 1

            names.Add(args.Substring(start, i - start))

            while i < args.Length && Char.IsWhiteSpace args[i] do
                i <- i + 1

        SessionCommand.BoardPost(List.ofSeq names, args.Substring i)

    let private parse (line: string) = split (line.Trim())

    let needsTerminal (line: string) : bool =
        match fst (parse line) with
        | "/editor"
        | "/config"
        | "/setup" -> true
        | _ -> false

    let private skills env cwd =
        Catalog.load env.home (if env.remote then None else Some cwd)
        |> List.filter (fun entry -> entry.kind = CatalogKind.Skill)

    let completions (env: LocalActions) cwd (editor: TextEditor) : Completion option =
        let before = editor.Text.Substring(0, editor.Cursor)
        let start = 1 + before.LastIndexOfAny separators
        let token = before.Substring start

        let matches (prefix: string) (s: string) =
            s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)

        let choices =
            if start = 0 && matches "/" token then
                let skills = skills env cwd |> List.map (fun entry -> "/" + entry.name)

                List.append names skills
                |> List.distinct
                |> List.filter (matches token)
                |> List.map (fun x -> x + " ")
            elif not env.remote && matches "@" token then
                let cut = max 1 (token.LastIndexOf('/') + 1)
                let path = token[1 .. cut - 1]

                match Workspace.listDir cwd path 4096 with
                | Error _ -> []
                | Ok listing ->
                    listing.entries
                    |> List.filter (matches token[cut..])
                    |> List.filter (String.exists Char.IsControl >> not)
                    |> List.map (fun name ->
                        "@"
                        + path
                        + name
                        + (if name.EndsWith("/", StringComparison.Ordinal) then
                               ""
                           else
                               " "))
            else
                []

        if choices.IsEmpty then
            None
        else
            Some
                {
                    start = start
                    choices = List.truncate 32 choices
                    index = 0
                }

    let private nonempty text =
        if String.IsNullOrWhiteSpace text then None else Some text

    let private configPath home = Path.Combine(home, "config.json")

    let saveConfig home (text: string) =
        let bytes = Utf8.encode text

        if bytes.Length > 1048576 then
            Error "Configuration exceeds 1 MiB."
        else
            Config.parseConfig bytes
            |> Result.map (fun _ ->
                Config.ensurePrivateDir home
                SafeFs.replaceFile (configPath home) bytes
                CommandEffect.Info "Saved config.json. Restart the engine to load it.")

    let private configure env ct =
        task {
            let path = configPath env.home

            let text =
                if UnixFileStatus.pathStatus path |> Option.isNone then
                    "{}"
                else
                    BoundedIO.readUtf8File 1048576 "config.json" path

            let! result = env.edit (text, ".json") ct
            return result |> Result.bind (saveConfig env.home)
        }

    let private setup env ct =
        task {
            if UnixFileStatus.pathStatus (configPath env.home) |> Option.isSome then
                return Error "config.json exists. Use /config to edit it."
            else
                let! result = Maintenance.setupWith env.home env.ask ct

                return
                    Result.map
                        (fun next -> CommandEffect.Info $"Saved config.json. {next} Restart the engine to load it.")
                        result
        }

    let private paste (client: EngineClient) (s: TuiState) cwd path ct =
        task {
            let! image =
                if path = "" then
                    ClientClipboard.readImage ct
                else
                    Task.FromResult(Ok(Some(Path.GetFullPath(path, cwd), path)))

            match image with
            | Error e -> return Error e
            | Ok None ->
                let! text = ClientClipboard.readText ct
                return Result.map CommandEffect.Paste text
            | Ok(Some(file, _)) ->
                try
                    if s.images.Length >= 8 then
                        return Error "Attachment tray full."
                    else
                        let bytes = BoundedIO.readDirectFile (8 * 1024 * 1024) "Image" file
                        let! media = client.uploadMedia s.meta.id { bytes = bytes } ct
                        return Ok(CommandEffect.Attach media)
                finally
                    if path = "" then
                        ClientClipboard.deleteStaged file
        }

    let private local (client: EngineClient) (s: TuiState) cwd command ct =
        task {
            let diff = command = "/diff"

            let exe, args =
                if diff then
                    "git",
                    [
                        "--no-pager"
                        "-c"
                        "core.hooksPath=/dev/null"
                        "-c"
                        "core.fsmonitor=false"
                        "-c"
                        "core.sshCommand=false"
                        "diff"
                        "--stat"
                        "--no-ext-diff"
                        "--no-textconv"
                    ]
                else
                    "/bin/sh", [ "-c"; command[1..] ]

            // runDirect filters PATH to absolute entries and supplies /usr/bin:/bin if none remain.
            let! result =
                Process.runDirect
                    {
                        command = exe
                        args = args
                        cwd = cwd
                        env = Config.currentLaunchEnv ()
                        stdin = [||]
                        timeoutMs = 30000
                        maxOutputBytes = 32768
                    }
                    ct

            match result with
            | Error e -> return Error e
            | Ok r ->
                let output = Encoding.UTF8.GetString r.stdout + Encoding.UTF8.GetString r.stderr
                let text = if r.truncated then output + "\n[truncated]" else output
                let mutable title = $"{command} · exit {r.exitCode}"

                if not diff && s.prefs.shareShellOutput then
                    let! reply =
                        client.sendCommand s.meta.id (SessionCommand.NoticeInput($"[Local shell] {title}\n{text}")) ct

                    title <-
                        title
                        + (match reply with
                           | CommandReply.Started _
                           | CommandReply.Accepted -> " · shared"
                           | CommandReply.Refused e -> " · " + e
                           | CommandReply.BoardPosted _
                           | CommandReply.Answer _
                           | CommandReply.Forked _ -> " · unexpected reply")

                return Ok(CommandEffect.Panel((if diff then TranscriptKind.Notice else Shell), title, text))
        }

    let private avatar cwd (prefs: TuiPreferences) args =
        match split args with
        | "off", "" ->
            Ok
                { prefs with
                    avatarMode = AvatarMode.Off
                }
        | "companion", pack ->
            Ok
                { prefs with
                    avatarMode = AvatarMode.Companion
                    avatarPack = nonempty pack |> Option.orElse prefs.avatarPack
                }
        | "3d", "" ->
            Ok
                { prefs with
                    avatarMode = AvatarMode.Model3D
                }
        | ("cells" | "kitty" | "sixel" | "auto"), "" ->
            TuiPreferences.parseDisplay args
            |> Result.map (fun display ->
                { prefs with
                    avatarDisplay = Some display
                })
        | _ ->
            let path = Path.GetFullPath(args, cwd)

            if Directory.Exists path then
                Ok
                    { prefs with
                        avatarMode = AvatarMode.Companion
                        avatarPack = Some path
                    }
            elif Avatar.AvatarOptions.isModelPath path && File.Exists path then
                Ok
                    { prefs with
                        avatarMode = AvatarMode.Model3D
                        avatarModelPath = Some path
                    }
            else
                Error "Expected an existing .pmx or .vrm file or companion directory."

    let private schedule remote (s: TuiState) args =
        match split args with
        | ("" | "list"), "" -> Ok ScheduleOp.List
        | "run", id when id <> "" -> Ok(ScheduleOp.Run id)
        | "remove", id when id <> "" -> Ok(ScheduleOp.Remove id)
        | "add", spec ->
            let rec flags acc (rest: string) =
                match split rest with
                | "--readonly", tail -> flags ("--readonly" :: acc) tail
                | ("--id" | "--once" | "--cron" | "--model" | "--agent" | "--cwd" as key), tail when tail <> "" ->
                    if tail[0] = '"' || tail[0] = '\'' then
                        let i = tail.IndexOf(tail[0], 1)

                        if i < 0 then
                            Error "Unclosed quote."
                        else
                            flags (tail[1 .. i - 1] :: key :: acc) (tail[i + 1 ..].TrimStart())
                    else
                        let value, more = split tail
                        flags (value :: key :: acc) more
                | _ ->
                    // Only the job is used. Select remote parsing to leave server paths untouched.
                    let argv =
                        [
                            "schedules"
                            "add"
                            if remote then
                                "--remote"
                                "http://localhost"
                            yield! List.rev acc
                            "--"
                            rest
                        ]

                    match Cli.parse (List.toArray argv) with
                    | Ok(Cli.Schedules(_, ScheduleOp.Add job)) ->
                        let cwd =
                            if List.contains "--cwd" acc then
                                job.session.cwd
                            else
                                s.meta.cwd

                        Ok(
                            ScheduleOp.Add
                                { job with
                                    session =
                                        { job.session with
                                            cwd = cwd
                                            env = Map.empty
                                        }
                                }
                        )
                    | Ok _ -> Error "Expected schedules add."
                    | Error e -> Error e

            flags [] spec
        | _ -> Error "Use /schedules list, add, remove or run."

    let private status (s: TuiState) =
        let m, h = s.meta, s.history

        String.concat
            "\n"
            [
                yield $"{m.title}  {m.id}  {h.status}"
                yield $"Model {m.model} · autonomy {m.autonomy} · plan {m.readOnly}"
                yield $"cwd {m.cwd}"
                for path, ro in m.addDirs do
                    yield $"Directory {path} · read-only {ro}"
                yield
                    $"Children {h.activeChildren.Length} · processes {h.activeProcs.Length} · approvals {h.pendingApprovals.Count}"
            ]

    let private context (h: HistorySnapshot) =
        let ctx = Context.project "" h.entries
        let turns = h.entries |> List.sumBy (fun e -> if e.event.IsModelTurn then 1 else 0)
        let tokens = Providers.estimateTokens ctx []
        let note = defaultArg h.latestNote "—"
        $"{turns} model turns · summary {ctx.summary.IsSome} · ~{tokens} transcript tokens\nNote  {note}"

    let private memory home cwd =
        let read scope =
            Memory.read home scope |> Result.map _.content |> Result.defaultWith id

        let project = Memory.projectIdForWorkspace cwd
        $"User memory\n{read MemoryScope.User}\nProject memory\n{read (MemoryScope.Project project)}"

    let private sessions (roots: SessionSummary list) =
        roots
        |> List.map (fun r -> $"{r.meta.id} · {r.status} · {r.meta.title} · {r.meta.cwd}")

    let private resolve (prefix: string) (roots: SessionSummary list) =
        match
            roots
            |> List.filter (fun r -> r.meta.id.StartsWith(prefix, StringComparison.Ordinal))
        with
        | [ one ] -> Ok one
        | [] -> Error "Unknown session."
        | _ -> Error "Ambiguous session ID."

    let private resolveChild target (children: ActiveChildSummary list) =
        match children |> List.tryFind (fun c -> c.sessionId = target) with
        | Some child -> Ok child
        | None ->
            match
                children
                |> List.filter (fun c -> c.name = target || c.sessionId.StartsWith(target, StringComparison.Ordinal))
            with
            | [ child ] -> Ok child
            | [] -> Error $"No active child matches '{target}'."
            | matches ->
                let short (c: ActiveChildSummary) = c.sessionId[..7]
                let counts = matches |> List.countBy short |> dict

                let ids =
                    matches
                    |> List.truncate 10
                    |> List.map (fun c -> if counts[short c] = 1 then short c else c.sessionId)
                    |> String.concat ", "

                let more = if matches.Length > 10 then ", …" else ""
                Error $"Ambiguous child '{target}' ({ids}{more}). Use a session ID or longer prefix."

    let private agentPage (children: ActiveChildSummary list) (filter: string) page =
        let size = 25
        let rows = ResizeArray<string>(size)
        let mutable total = 0

        for child in children do
            if
                filter = ""
                || child.name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || child.sessionId.Contains(filter, StringComparison.OrdinalIgnoreCase)
            then
                if total / size + 1 = page then
                    rows.Add $"{child.name} · {child.sessionId}"

                total <- total + 1

        if total = 0 then
            let message = "No matching active children."
            if page = 1 then Ok [ message ] else Error message
        else
            let pages = 1 + (total - 1) / size

            if page < 1 || page > pages then
                let hint =
                    if filter = "" then
                        " (use /agents <filter> 1 to search by ID)"
                    else
                        ""

                Error $"Expected a page from 1 to {pages}{hint}."
            else
                let offset = (page - 1) * size

                Ok
                    [
                        yield $"Showing {offset + 1}-{offset + rows.Count} of {total} active children"
                        yield! rows
                        if page < pages then
                            let next = if filter = "" then "/agents" else $"/agents {filter}"
                            yield $"{next} {page + 1} or /agents <filter>"
                    ]

    let private saved home prefs =
        TuiPreferences.save home prefs
        CommandEffect.Preferences prefs

    let dispatch
        (env: LocalActions)
        (client: EngineClient)
        (s: TuiState)
        (line: string)
        (ct: CancellationToken)
        : Task<Result<CommandEffect, string>> =
        let m, h, p = s.meta, s.history, s.prefs
        let verb, args = parse line
        let localCwd = if env.remote then Environment.CurrentDirectory else m.cwd
        let info = CommandEffect.Info >> Ok

        let lines rows =
            if List.isEmpty rows then
                info "None"
            else
                info (String.concat "\n" rows)

        let switch (root: SessionSummary) =
            task {
                let! snapshot = client.getHistory root.meta.id 0L ct
                return Ok(CommandEffect.Switch snapshot)
            }

        let send id cmd =
            task {
                match! client.sendCommand id cmd ct with
                | CommandReply.Accepted when cmd.IsRename || cmd.IsUpdateSettings -> return info "Session updated."
                | CommandReply.Started _
                | CommandReply.Accepted -> return Ok CommandEffect.Sent
                | CommandReply.Refused e -> return Error e
                | CommandReply.Forked summary -> return! switch summary
                | CommandReply.BoardPosted(entry, notified, offline) ->
                    let recipients =
                        if notified.IsEmpty then
                            "none"
                        else
                            String.concat ", " notified

                    let missed =
                        if offline.IsEmpty then
                            ""
                        else
                            " · offline " + String.concat ", " offline

                    return info $"Board #{entry.seq} · notified {recipients}{missed}"
                | CommandReply.Answer answer ->
                    return Ok(CommandEffect.Panel(AssistantMessage, "Aside · " + args, answer))
            }

        let run cmd = send m.id cmd

        let setting item =
            run (SessionCommand.UpdateSettings [ item ])

        let submit text images =
            match h.status with
            | SessionStatus.Idle -> run (SessionCommand.UserInput(text, images))
            | SessionStatus.Working
            | SessionStatus.NeedsApproval ->
                if images.IsEmpty then
                    run (SessionCommand.Steer text)
                else
                    Task.FromResult(Error "Send images when the session is idle.")

        task {
            match verb, args with
            | ("/new" | "/clear"), "" ->
                let! root =
                    client.createSession
                        {
                            cwd = m.worktree |> Option.map _.baseRepo |> Option.defaultValue m.cwd
                            title = ""
                            model = nonempty m.model
                            autonomy = Some m.autonomy
                            readOnly = m.readOnly
                            addDirs = m.addDirs
                            template = m.template
                            worktree = false
                            env = if env.remote then Map.empty else Config.currentLaunchEnv ()
                        }
                        ct

                return! switch root
            | "/resume", _ ->
                let! roots = client.listSessions ct

                if args = "" then
                    return lines (sessions roots)
                else
                    match resolve args roots with
                    | Ok root -> return! switch root
                    | Error e -> return Error e
            | ("/fork" | "/rewind"), _ ->
                let cuts = History.settledCutpoints h.entries

                let cut =
                    if args = "" then
                        List.tryLast cuts
                    else
                        match Int64.TryParse args with
                        | true, 0L when verb = "/rewind" -> Some 0L
                        | true, n when List.contains n cuts -> Some n
                        | _ -> None

                match verb, cut with
                | "/rewind", _ when args = "" -> return lines (cuts |> List.map string)
                | _, None -> return Error "Expected a settled sequence. List them with /rewind."
                | "/rewind", Some n -> return! run (SessionCommand.Rewind n)
                | _, Some n -> return! run (SessionCommand.Fork n)
            | "/rename", _ when args <> "" -> return! run (SessionCommand.Rename args)
            | ("/exit" | "/quit"), "" -> return Ok CommandEffect.Exit
            | ("/exit" | "/quit"), "stop" ->
                let! result = run SessionCommand.Cancel
                return result |> Result.map (fun _ -> CommandEffect.Exit)
            | "/compact", _ -> return! run (SessionCommand.Compact(nonempty args))
            | "/plan", ("" | "on" | "off") ->
                return! setting (Setting.Plan(args = "on" || (args = "" && not m.readOnly)))
            | "/model", "" ->
                let! models = client.listModels ct
                return lines [ for model in models -> $"{model.name} · {model.provider} / {model.model}" ]
            | "/model", name -> return! setting (Setting.Model name)
            | "/autonomy", "" -> return info $"{m.autonomy}"
            | "/autonomy", "ask" -> return! setting (Setting.Autonomy Autonomy.Ask)
            | "/autonomy", "auto" -> return! setting (Setting.Autonomy Autonomy.Auto)
            | "/autonomy", "full" -> return! setting (Setting.Autonomy Autonomy.Full)
            | "/add-dir", path when path <> "" && path <> "--ro" ->
                let ro = path.StartsWith("--ro ", StringComparison.Ordinal)
                let path = if ro then path[5..].TrimStart() else path
                return! setting (Setting.AddDir(Path.GetFullPath(path, m.cwd), ro))
            | "/config", "" -> return! configure env ct
            | "/setup", "" -> return! setup env ct
            | "/status", "" -> return info (status s)
            | "/context", "" -> return info (context h)
            | "/note", "" -> return info (defaultArg h.latestNote "No note.")
            | ("/memory" | "/diff"), _ when env.remote ->
                return Error $"{verb} is local-only and unavailable with --remote."
            | "/memory", "" -> return info (memory env.home m.cwd)
            | "/board", "" ->
                let! posts = client.getBoard m.id 0L ct

                let body =
                    match posts with
                    | [] -> "No board posts."
                    | entries ->
                        entries
                        |> List.map (fun e -> Cli.boardTitle e + "\n" + e.text)
                        |> String.concat "\n\n"

                return Ok(CommandEffect.Panel(TranscriptKind.Notice, "Board", body))
            | "/board", _ -> return! run (boardPost args)
            | "/agents", _ ->
                let op, tail = split args
                let target, message = split tail

                match op with
                | "stop" when tail <> "" ->
                    let! roots = client.listSessions ct

                    match resolve tail roots with
                    | Ok root -> return! send root.meta.id SessionCommand.Cancel
                    | Error e -> return Error e
                | "steer" when target = "all" && message <> "" ->
                    return! run (SessionCommand.BoardPost([ "all" ], message))
                | "focus" when tail = "off" -> return Ok(CommandEffect.FocusAgent None)
                | ("steer" | "kill" | "focus") when target <> "" && (op = "steer") = (message <> "") ->
                    match resolveChild target h.activeChildren with
                    | Error e -> return Error e
                    | Ok child when op = "focus" -> return Ok(CommandEffect.FocusAgent(Some child.sessionId))
                    | Ok child when op = "kill" -> return! send child.sessionId SessionCommand.Cancel
                    | Ok child -> return! send child.sessionId (SessionCommand.Steer message)
                | "stop"
                | "steer"
                | "kill"
                | "focus" -> return Error $"Use {agentsUsage}."
                | _ ->
                    let text = if tail = "" then op else tail

                    let number =
                        Int32.TryParse(
                            text,
                            Globalization.NumberStyles.None,
                            Globalization.CultureInfo.InvariantCulture
                        )

                    let page =
                        match tail, number with
                        | "", (true, n) -> agentPage h.activeChildren "" n
                        | "", (false, _) -> agentPage h.activeChildren op 1
                        | _, (true, n) -> agentPage h.activeChildren op n
                        | _, (false, _) -> Error $"Use {agentsUsage}."

                    match page with
                    | Error e -> return Error e
                    | Ok rows ->
                        let! roots = client.listSessions ct

                        let background =
                            roots
                            |> List.filter (fun r -> r.meta.id <> m.id && r.status <> SessionStatus.Idle)
                            |> sessions

                        return lines (List.append rows background)
            | "/schedules", _ ->
                match env.manageSchedules, schedule env.remote s args with
                | None, _ -> return Error Cli.schedulesUnavailable
                | Some _, Error e -> return Error e
                | Some manage, Ok op ->
                    match! manage op ct with
                    | ScheduleReply.Refused e -> return Error e
                    | ScheduleReply.Started id -> return info $"Started {id}"
                    | ScheduleReply.Entries jobs ->
                        return lines [ for j in jobs -> $"{j.id} · {j.trigger} · {j.prompt}" ]
            | "/procs", "" -> return lines [ for proc in h.activeProcs -> $"{proc.procId}  {proc.launchCommand}" ]
            | "/procs", _ when args.StartsWith("kill ", StringComparison.Ordinal) ->
                return! run (SessionCommand.KillProc(args[5..].Trim()))
            | "/btw", _ when args <> "" -> return! run (SessionCommand.Btw args)
            | "/review", _ ->
                return!
                    submit
                        ("Review the current changes for correctness, regressions and missing tests. Cite files and lines, prioritizing concrete findings. "
                         + args)
                        []
            | "/search", _ -> return Ok(CommandEffect.Search args)
            | "/editor", _ ->
                let draft =
                    if args <> "" || s.editor.Text.Trim() = "/editor" then
                        args
                    else
                        s.editor.Text

                let! result = env.edit (draft, ".md") ct
                return Result.map CommandEffect.Draft result
            | "/copy", "" ->
                match
                    s.transcript.Entries
                    |> List.tryFindBack (fun row ->
                        row.kind = AssistantMessage
                        && row.complete
                        && not (row.id.StartsWith("local-", StringComparison.Ordinal)))
                with
                | None -> return Error "No assistant message."
                | Some row ->
                    let! result = env.copy row.text ct
                    return result |> Result.map (fun via -> CommandEffect.Info $"Copied via {via}.")
            | "/paste", _ -> return! paste client s localCwd args ct
            | "/theme", _ ->
                let catalog, warnings = TuiPreferences.themes env.home

                if args = "" then
                    return
                        lines
                            [
                                yield! ClientTheme.ordered |> List.map _.key
                                yield! catalog.Keys
                                yield! warnings
                            ]
                else
                    return
                        VsCodeTheme.parseArgument catalog args
                        |> Result.map (fun theme -> saved env.home { p with theme = theme })
            | "/avatar", "" ->
                return
                    info
                        $"Avatar {TuiPreferences.modeName p.avatarMode} · /avatar off | companion [pack] | 3d | .pmx/.vrm path | auto | cells | sixel | kitty"
            | "/avatar", _ -> return avatar localCwd p args |> Result.map (saved env.home)
            | "/help", "" -> return info help
            | "!share", "" ->
                return
                    Ok(
                        saved
                            env.home
                            { p with
                                shareShellOutput = not p.shareShellOutput
                            }
                    )
            | "/diff", "" -> return! local client s localCwd "/diff" ct
            | _ when verb.StartsWith("!", StringComparison.Ordinal) -> return! local client s localCwd (line.Trim()) ct
            | _ when List.contains verb names -> return Error $"Invalid arguments for {verb}. See /help."
            | _ when verb.StartsWith("/", StringComparison.Ordinal) ->
                match skills env m.cwd |> List.tryFind (fun entry -> entry.name = verb[1..]) with
                | None -> return Error $"Unknown command {verb}. See /help."
                | Some entry ->
                    let body =
                        if entry.body.Contains("$ARGUMENTS", StringComparison.Ordinal) then
                            entry.body.Replace("$ARGUMENTS", args)
                        else
                            entry.body + "\n" + args

                    if entry.fromRepo then
                        return! run (SessionCommand.NoticeInput body)
                    else
                        return! submit body []
            | _ -> return! submit line (List.rev s.images)
        }
