module Galatea.App.Program

open System
open System.IO
open System.Threading
open System.Runtime.InteropServices
open System.Threading.Tasks
open Galatea.Protocol
open Galatea.Tui
open Galatea.App
open Galatea.App.Backend
open Galatea.App.Common
open Galatea.App.Providers
open Galatea.App.Transport

let private connectHost start cancellation =
    let directory = AgentDirectory.defaultPath ()

    if start then
        SocketClientConnection.Connect(directory, cancellation)
    else
        SocketClientConnection.AttachRunning(directory, cancellation)

let private withConnection (connection: IClientConnection) (work: IClientConnection -> Task<Result<'value, string>>) =
    task {
        let! outcome =
            task {
                try
                    return! work connection
                // boundary: Attached work captures runtime failure so connection.Close() still runs before returning.
                with error ->
                    return Error error.Message
            }

        do! connection.Close()
        return outcome
    }

/// Runs `work` with an attached connection to the background host, starting the host when `start` is set.
let private withHost start cancellation work =
    task {
        match! connectHost start cancellation with
        | Error detail -> return Error detail
        | Ok connection -> return! withConnection connection work
    }

let private connectTerminal (connect: unit -> Task<Result<IClientConnection, string>>) resolve =
    task {
        match! connect () with
        | Error detail -> return Error detail
        | Ok connection ->
            let startup = ResizeArray<ServerFrame>()

            let observe =
                function
                | (ServerFrame.Event(HostEvent.Host _) | ServerFrame.Event(HostEvent.StartupNotice _)) as frame ->
                    startup.Add frame
                | _ -> ()

            let! selected =
                task {
                    try
                        return! resolve observe connection
                    // boundary: A failed startup query leaves the connection with the caller for cleanup.
                    with error ->
                        return Error error.Message
                }

            match selected with
            | Ok session -> return Ok(connection, startup, session)
            | Error detail ->
                do! connection.Close()
                return Error detail
    }

let private launchAttached autoSetup selector =
    let directory = AgentDirectory.defaultPath ()

    let connect () =
        connectTerminal (fun () -> connectHost true CancellationToken.None) (fun observe connection ->
            match selector with
            | None -> Task.FromResult(Ok None)
            | Some name ->
                task {
                    let! session = CliRequest.namedSession observe connection CancellationToken.None name
                    return Result.map Some session
                })

    TerminalClient.runWithStartup
        (SetupCommand.services directory true)
        autoSetup
        (Path.Combine(directory, "tui.json"))
        (Directory.GetCurrentDirectory())
        connect
        CancellationToken.None

let private listSessions () =
    withHost true CancellationToken.None (fun connection ->
        task {
            let mutable cursor = None
            let mutable outcome = None

            while outcome.IsNone do
                let query =
                    Request.Sessions(
                        Guid.NewGuid().ToString("N"),
                        { SessionsQuery.empty with
                            include_ended = true
                            cursor = cursor
                        }
                    )

                match! CliRequest.send connection CancellationToken.None query with
                | Error detail -> outcome <- Some(Error detail)
                | Ok(ServerFrame.Reply(_, HostReply.Sessions(page))) ->
                    for entry in page.entries do
                        let session = entry.snapshot

                        Console.WriteLine(
                            "{0}\t{1}\t{2}\t{3}",
                            session.selector,
                            session.state.key,
                            SessionDisplay.listed entry,
                            WorkspaceSnapshot.directory session.workspace |> Option.defaultValue "(none)"
                        )

                    cursor <- page.cursor

                    if cursor.IsNone then
                        outcome <- Some(Ok())
                | Ok _ -> outcome <- Some(Error Response.mismatch)

            return outcome.Value
        })

let private stop selector =
    withHost false CancellationToken.None (fun connection ->
        task {
            match selector with
            | None ->
                match!
                    CliRequest.send connection CancellationToken.None (Request.QuitAgent(Guid.NewGuid().ToString("N")))
                with
                | Error detail -> return Error detail
                | Ok _ ->
                    Console.WriteLine("The background host is stopping; its running work is cancelled.")
                    return Ok()
            | Some selector ->
                let stopSession session connection =
                    task {
                        let control =
                            Request.Control(CliRequest.id (), ControlRequest.Cancel(session, None))

                        match! CliRequest.send connection CancellationToken.None control with
                        | Error detail -> return Error detail
                        | Ok _ ->
                            Console.WriteLine($"Stopped the work of {selector}.")
                            return Ok()
                    }

                return! CliRequest.withNamedSession selector CancellationToken.None stopSession connection
        })

/// Runs `work` with a token that Ctrl+C, SIGTERM, and SIGHUP cancel, so shutdown is orderly.
let private shutdownHandlers (shutdown: CancellationTokenSource) =
    let gate = Lock()
    let mutable disposed = false

    let requestShutdown () =
        Galatea.Sync.withLock gate (fun () ->
            if not disposed then
                shutdown.Cancel())

    let cancel =
        ConsoleCancelEventHandler(fun _ event ->
            event.Cancel <- true
            requestShutdown ())

    let register signal =
        PosixSignalRegistration.Create(
            signal,
            fun context ->
                context.Cancel <- true
                requestShutdown ()
        )

    let term = register PosixSignal.SIGTERM

    try
        let hangup = register PosixSignal.SIGHUP
        Console.CancelKeyPress.AddHandler cancel

        { new IDisposable with
            member _.Dispose() =
                Galatea.Sync.withLock gate (fun () -> disposed <- true)
                Console.CancelKeyPress.RemoveHandler cancel
                hangup.Dispose()
                term.Dispose()
        }
    with _ ->
        term.Dispose()
        reraise ()

let private withShutdown (work: CancellationToken -> 'value) =
    use shutdown = new CancellationTokenSource()
    use _handlers = shutdownHandlers shutdown
    work shutdown.Token

let private withShutdownAsync (work: CancellationToken -> Task<'value>) =
    task {
        use shutdown = new CancellationTokenSource()
        use _handlers = shutdownHandlers shutdown
        return! work shutdown.Token
    }

let private finish (execution: Task<Result<unit, string>>) =
    match execution.GetAwaiter().GetResult() with
    | Ok() -> 0
    | Error detail ->
        Console.Error.WriteLine($"galatea: {detail}")
        2

let private attachSelected selection =
    let preferences = Path.Combine(AgentDirectory.defaultPath (), "tui.json")

    let workdir =
        match selection with
        | SessionSelection.ContinueWorkdir path -> path.value
        | _ -> Directory.GetCurrentDirectory()

    let connect () =
        connectTerminal (fun () -> withShutdownAsync (connectHost true)) (fun observe connection ->
            task {
                let! selected =
                    withShutdownAsync (fun cancellation ->
                        PrintClient.resolveWith observe connection cancellation selection)

                return selected |> Result.map (Option.map _.session)
            })

    TerminalClient.runWithStartup
        (SetupCommand.services (AgentDirectory.defaultPath ()) true)
        false
        preferences
        workdir
        connect
        CancellationToken.None
    |> finish

let private print options =
    withShutdown (fun cancellation ->
        let output = PrintClient.RunOutput(options.format, Console.Out)

        let execution =
            task {
                try
                    use input =
                        if Console.IsInputRedirected then
                            Console.OpenStandardInput()
                        else
                            Stream.Null

                    let redirected = if Console.IsInputRedirected then Some input else None

                    match! PrintClient.readPrompt redirected options.prompt cancellation with
                    | Error reason -> return Error reason
                    | Ok text ->
                        return!
                            withHost true cancellation (fun connection ->
                                PrintClient.run options text output connection cancellation)
                with :? OperationCanceledException when cancellation.IsCancellationRequested ->
                    return Error "The headless turn was interrupted."
            }

        let outcome = execution.GetAwaiter().GetResult()
        output.Finish outcome
        Task.FromResult outcome |> finish)

let private printHostStatus (status: HostStatusSnapshot) =
    let uptime = TimeSpan.FromMilliseconds(float status.uptime_ms).ToString("c")

    let sessionBytes =
        status.sessions_dir_bytes
        |> Option.map (fun bytes -> $"{bytes} B")
        |> Option.defaultValue "unavailable"

    Console.WriteLine(
        $"Host PID {status.pid} | uptime {uptime} | clients {status.connected_clients} | leaf slots {status.leaf_tasks_running}/{status.leaf_tasks_limit} ({status.leaf_tasks_pending} pending) | storage db {status.db_bytes} B, wal {status.wal_bytes} B, sessions {sessionBytes}"
    )

let private printStatusSessions previous (sessions: HostSessionStatus list) =
    for session in sessions do
        let indent = if session.parent.IsSome then "  " else ""

        let identity =
            if session.selector = session.session then
                session.session
            else
                $"%s{session.selector} (%s{session.session})"

        let failures =
            if session.consecutive_tool_failures > 0 then
                $" | failures %d{session.consecutive_tool_failures}"
            else
                ""

        let budget =
            session.budget_limit
            |> Option.map (fun value -> $"/%d{value}")
            |> Option.defaultValue ""

        if previous <> Some session.session then
            let parent =
                session.parent
                |> Option.map (fun id -> " | parent " + id)
                |> Option.defaultValue ""

            Console.WriteLine(
                $"{indent}{identity} | {session.state.key} | {session.model} | steps {session.turn_steps}{failures} | tokens {session.tokens_charged}{budget} | {session.workdir}{parent}"
            )

        let childIndent = indent + "  "

        for task in session.tasks do
            let elapsed =
                task.elapsed_ms
                |> Option.map (fun value -> $" | %d{value} ms")
                |> Option.defaultValue ""

            Console.WriteLine($"{childIndent}{task.task_id} | {task.name} | {task.state.key}{elapsed}")

let private status watch json =
    withShutdown (fun cancellation ->
        try
            withHost false cancellation (fun connection ->
                task {
                    try
                        let mutable outcome = Ok()
                        let mutable running = true

                        while running && not cancellation.IsCancellationRequested do
                            let pages = ResizeArray<HostStatusSnapshot>()
                            let mutable cursor = None
                            let mutable previous = None
                            let mutable more = true

                            while more do
                                let query = Request.HostStatus(CliRequest.id (), cursor, None)

                                match! CliRequest.send connection cancellation query with
                                | Ok(ServerFrame.Reply(_, HostReply.HostStatus(snapshot))) ->
                                    if json then
                                        pages.Add snapshot
                                    else
                                        if cursor.IsNone then
                                            if watch && not Console.IsOutputRedirected then
                                                Console.Write("\u001b[2J\u001b[H")

                                            printHostStatus snapshot

                                        printStatusSessions previous snapshot.sessions
                                        previous <- snapshot.sessions |> List.tryLast |> Option.map _.session

                                    cursor <- snapshot.cursor
                                    more <- cursor.IsSome
                                | reply ->
                                    outcome <-
                                        match reply with
                                        | Ok _ -> Error Response.mismatch
                                        | Error detail -> Error detail

                                    more <- false

                            if Result.isOk outcome && json then
                                Console.WriteLine(
                                    Protocol.encodeStatus (HostStatusSnapshot.merge (pages[0], Seq.skip 1 pages))
                                )

                            running <- watch && Result.isOk outcome

                            if running then
                                do! Task.Delay(TimeSpan.FromSeconds 1., cancellation)

                        return
                            if cancellation.IsCancellationRequested then
                                Ok()
                            else
                                outcome
                    with :? OperationCanceledException when cancellation.IsCancellationRequested ->
                        return Ok()
                })
            |> finish

        with :? OperationCanceledException when cancellation.IsCancellationRequested ->
            0)

let private listWorktrees send cursor pageSize json =
    task {
        let jsonRows = ResizeArray<WorktreeSnapshot>()
        let mutable cursor = cursor
        let mutable first = true
        let mutable sealedRows = false
        let mutable outcome = None

        while outcome.IsNone do
            match! send (WorktreeRequest.List(cursor, pageSize)) with
            | Ok(ServerFrame.Reply(_, HostReply.Worktree(WorktreeReply.Listed(rows, next)))) ->
                if json then
                    jsonRows.AddRange rows
                else
                    if first then
                        if rows.IsEmpty then
                            Console.WriteLine("No managed worktrees.")
                        else
                            Console.WriteLine("id\tstate\tstatus\towner\tborrowers\tpath")

                    for row in rows do
                        Console.WriteLine(
                            "{0}\t{1}\t{2}\t{3}\t{4}\t{5}",
                            row.id,
                            row.state.key,
                            row.status.key,
                            defaultArg row.owner_session "-",
                            row.borrowers,
                            row.path
                        )

                    sealedRows <-
                        sealedRows
                        || (rows |> List.exists (fun row -> row.state = SnapshotWorktreeState.Sealed))

                first <- false
                cursor <- next

                if next.IsNone then
                    if json then
                        Console.WriteLine(
                            Protocol.encodeWorktreeReply (WorktreeReply.Listed(List.ofSeq jsonRows, None))
                        )
                    elif sealedRows then
                        Console.WriteLine("Use galatea worktrees prune to reclaim eligible sealed checkouts.")

                    outcome <- Some(Ok())
            | Ok _ -> outcome <- Some(Error Response.mismatch)
            | Error reason -> outcome <- Some(Error reason)

        return outcome.Value
    }

let private worktrees request json =
    withHost true CancellationToken.None (fun connection ->
        let send request =
            CliRequest.send connection CancellationToken.None (Request.Worktree(Guid.NewGuid().ToString("N"), request))

        match request with
        | WorktreeRequest.List(cursor, size) -> listWorktrees send cursor size json
        | _ ->
            task {
                match! send request with
                | Ok(ServerFrame.Reply(_, HostReply.Worktree(reply))) when json ->
                    Console.WriteLine(Protocol.encodeWorktreeReply reply)
                    return Ok()
                | Ok(ServerFrame.Reply(_, HostReply.Worktree(WorktreeReply.Applied(wt, target, stat)))) ->
                    Console.WriteLine($"Applied worktree {wt.id} to {target}.")
                    Console.WriteLine(stat)

                    if wt.state = SnapshotWorktreeState.Reclaimed then
                        Console.WriteLine("(worktree reclaimed; Session history kept)")
                    else
                        Console.WriteLine(
                            $"Inspect changes with git status/diff; reclaim later with 'galatea worktrees prune --id {wt.id}'."
                        )

                    return Ok()
                | Ok(ServerFrame.Reply(_, HostReply.Worktree(WorktreeReply.Reclaimed wt))) ->
                    Console.WriteLine($"Reclaimed worktree {wt.id} (Session history kept).")
                    return Ok()
                | Ok(ServerFrame.Reply(_, HostReply.Worktree(WorktreeReply.Pruned(reclaimed, skipped, failed)))) ->
                    Console.WriteLine("Reclaimed {0} worktree(s). {1}", reclaimed.Length, String.concat " " reclaimed)

                    if not skipped.IsEmpty then
                        Console.WriteLine("Skipped: {0}", String.concat " " skipped)

                        Console.WriteLine(
                            "Inspect with galatea worktrees list. Close open borrowers first. Use prune --id <id> for one checkout or --all-sealed to include dirty and unmerged changes."
                        )

                    for failure in failed do
                        Console.Error.WriteLine($"Failed {failure.worktree_id}: {failure.reason}")

                    return
                        if failed.IsEmpty then
                            Ok()
                        else
                            Error "Worktree pruning failed."
                | Ok _ -> return Error Response.mismatch
                | Error reason -> return Error reason
            })
    |> finish

let private deleteSession selector force =
    let delete session connection =
        task {
            let command = Request.DeleteSession(CliRequest.id (), session, force)

            match! CliRequest.send connection CancellationToken.None command with
            | Ok(ServerFrame.Reply(_, HostReply.Deleted(_, count))) ->
                Console.WriteLine($"Deleted {selector} ({count} Session(s) removed).")
                return Ok()
            | Ok _ -> return Error Response.mismatch
            | Error detail -> return Error detail
        }

    withHost true CancellationToken.None (CliRequest.withNamedSession selector CancellationToken.None delete)
    |> finish

let private host background =
    let directory = AgentDirectory.defaultPath ()

    withShutdown (fun shutdown ->
        let beforeStart () =
            if background then
                Supervisor.detach directory

        let ready () =
            if not background then
                Console.Error.WriteLine($"Host ready. Application data: {directory}")

                Console.Error.WriteLine(
                    "Run galatea in another terminal to attach. Ctrl+C stops the host and its running work."
                )

        let idleExit =
            if background then
                Some Supervisor.firstConnectionGrace
            else
                None

        finish (AgentBackend.start Composition.services directory idleExit beforeStart ready shutdown))

let private usage (output: TextWriter) =
    output.WriteLine
        "Usage: galatea [setup | attach [session] | list | status [--watch] [--json] | delete <session> [--force] | stop [session] | host | backup <destination> | restore <source> | migrate <old-dir> <new-dir> [--dry-run] | auth <action> [absolute-auth-file]]"

    output.WriteLine ""
    output.WriteLine "  galatea                 Start a new conversation in the background host, starting it if needed."

    output.WriteLine
        "                          The background host exits once all clients leave and running work drains."

    output.WriteLine
        "  galatea attach [session]  Open the terminal client on an existing Session (a selector from list)."

    output.WriteLine
        "  galatea setup           Configure a provider, model, and optional companion before opening a workspace."

    output.WriteLine "  galatea -c, --continue   Attach to the most recent open root Session in the working directory."
    output.WriteLine "  galatea -r, --resume <selector>  Attach to a specific Session."
    output.WriteLine "  galatea -p, --print [prompt]  Run one turn on the shared host. Reads redirected UTF-8 input."

    output.WriteLine
        "    --output-format text|json|stream-json  Print text (default), one result, or wire notifications."

    output.WriteLine "    --continue or --resume <selector>       Use an existing Session for this turn."
    output.WriteLine "    --workdir <dir>  Override the working directory or the directory searched by --continue."
    output.WriteLine "    --provider <name>  --model <id>  --effort <level>"
    output.WriteLine "    --permission-mode auto|ask|plan|bypass  --max-budget <tokens>"
    output.WriteLine "  galatea debug request <session> [--json]  Preview the request at the current head."
    output.WriteLine "  galatea list            List Sessions: selector, state, title, and working directory."
    output.WriteLine "  galatea worktrees apply <id> [--workdir <dir>] [--reclaim] [--json]  Apply a sealed checkout."
    output.WriteLine "  galatea worktrees [list] [--json]  Inspect managed checkouts."

    output.WriteLine
        "  galatea worktrees prune [--id <id>] [--all-sealed] [--json]  Reclaim checkouts and keep Session history."

    output.WriteLine "  galatea status [--watch] [--json]  Inspect the running host and its open Sessions."

    output.WriteLine
        "  galatea delete <session> [--force]  Delete a Session and its descendants. --force closes active work first."

    output.WriteLine
        "  galatea stop [session]  Stop a Session's running work, or stop the background host and all its work."

    output.WriteLine
        "  galatea host            Run the host in this terminal instead of the background. Ctrl+C stops it."

    output.WriteLine "  galatea backup <destination>  Back up the store while no host runs."
    output.WriteLine "  galatea restore <source>      Restore into a new GALATEA_HOME directory that does not exist."

    output.WriteLine
        "  galatea migrate <old-dir> <new-dir> [--dry-run]  Migrate Session paths and workspace memory offline."

    output.WriteLine ""
    output.WriteLine "ChatGPT authentication actions:"
    output.WriteLine "  login    Sign in; SSH and headless Linux sessions show forwarding instructions."
    output.WriteLine "  consent  Request ChatGPT plan permission for a registration."
    output.WriteLine "  status   Show the selected account and plan permission."
    output.WriteLine "  models   List available models without inference."
    output.WriteLine "  logout   Revoke the session and clear local tokens."
    output.WriteLine "Use the same absolute-auth-file argument for commands on a separate registration."
    output.WriteLine "If a running host has used a registration whose account changes, run /stop-host and reconnect."
    output.WriteLine ""
    output.WriteLine "Configuration: ~/.galatea/config.json; set GALATEA_HOME to an absolute directory to change it."

    output.WriteLine "In the terminal UI, type /config to choose a provider and model."

    output.WriteLine
        "Set API-key environment variables before starting the backend; .env files are not loaded automatically."

    output.WriteLine "Restart the host after changing its environment variables. Use /reload for MCP and Skills."
    output.WriteLine "Type / in the terminal UI for commands and Help."
    output.WriteLine "Use galatea -p for non-interactive runs."

let private printMigration directory (report: WorkspaceMigrationReport) =
    if report.dryRun then
        if report.sessions.IsEmpty && report.memory.IsEmpty then
            Console.WriteLine($"Dry run: no Sessions or workspace memory matched {report.oldDirectory}.")
        else
            Console.WriteLine(
                $"Dry run: would migrate workspace paths from {report.oldDirectory} to {report.newDirectory}."
            )

            Console.WriteLine($"  Sessions to update: {report.sessions.Length}")

            for session in report.sessions do
                let identity =
                    Galatea.Agent.StoreMigration.formatSessionIdentity session.id session.selector

                Console.WriteLine($"    {identity}: {session.oldPath} -> {session.newPath}")

            for entry in report.memory do
                match entry.status with
                | MemoryMigrationStatus.Copied ->
                    Console.WriteLine($"  Would copy workspace memory: {entry.sourcePath} -> {entry.targetPath}")
                | MemoryMigrationStatus.SkippedExisting ->
                    Console.WriteLine(
                        $"  Would skip workspace memory (destination exists): {entry.targetPath} (source: {entry.sourcePath})"
                    )

            Console.WriteLine("No changes were made.")
    elif report.sessions.IsEmpty && report.memory.IsEmpty then
        Console.WriteLine($"No Sessions or workspace memory matched {report.oldDirectory}. Nothing changed.")
    else
        Console.WriteLine($"Migrated workspace paths from {report.oldDirectory} to {report.newDirectory}.")
        Console.WriteLine($"  Updated {report.sessions.Length} Session(s).")

        for entry in report.memory do
            match entry.status with
            | MemoryMigrationStatus.Copied ->
                Console.WriteLine($"  Copied workspace memory to {entry.targetPath} (kept {entry.sourcePath}).")
            | MemoryMigrationStatus.SkippedExisting ->
                Console.WriteLine(
                    $"  Skipped workspace memory copy because {entry.targetPath} already exists (kept {entry.sourcePath})."
                )

    if not report.permissionReminders.IsEmpty then
        Console.WriteLine(
            $"Reminder: review and update permission rules in {Config.configurationPath directory} manually:"
        )

        for reminder in report.permissionReminders do
            Console.WriteLine($"  permissions.{reminder.section}: {reminder.rule}")

let private run arguments =
    let complete =
        function
        | Ok() -> 0
        | Error detail ->
            Console.Error.WriteLine($"galatea: {detail}")
            2

    let interactive launch =
        if Console.IsInputRedirected || Console.IsOutputRedirected then
            complete (Error "Use galatea -p for non-interactive runs.")
        else
            launch ()

    let attach autoSetup selector =
        interactive (fun () -> (launchAttached autoSetup selector).GetAwaiter().GetResult() |> complete)

    match arguments with
    | [| "--help" |]
    | [| "-h" |]
    | [| "help" |]
    | [| "auth" |] ->
        usage Console.Out
        0
    | args when CliArgs.isHelp args ->
        usage Console.Out
        0
    | args when Array.tryHead args = Some "setup" ->
        match CliArgs.setup args with
        | Error reason -> complete (Error reason)
        | Ok() -> SetupCommand.run CancellationToken.None |> finish
    | [| "auth"; action |] -> AuthCommands.run action None |> complete
    | [| "auth"; action; path |] -> AuthCommands.run action (Some path) |> complete
    | [| "backup"; destination |] when not (destination.StartsWith("-", StringComparison.Ordinal)) ->
        match Maintenance.backup (AgentDirectory.defaultPath ()) destination with
        | Error detail -> complete (Error detail)
        | Ok() ->
            Console.WriteLine($"Backup saved to {Path.GetFullPath destination}.")
            Console.WriteLine("It includes every Session's history and Session files.")

            Console.WriteLine(
                "Workspace files, configuration, credentials, packages, and user AGENTS.md require separate backups."
            )

            0
    | [| "restore"; source |] when not (source.StartsWith("-", StringComparison.Ordinal)) ->
        let directory = AgentDirectory.defaultPath ()

        match Maintenance.restore directory source with
        | Error detail -> complete (Error detail)
        | Ok() ->
            Console.WriteLine($"Backup restored to {directory}.")

            Console.WriteLine("Host startup settles interrupted work without replaying external operations.")

            Console.WriteLine(
                "Configure providers and tools in {0} before resuming work.",
                Path.Combine(directory, "config.json")
            )

            Console.WriteLine(
                "Restore workspace files, credentials, packages, and user AGENTS.md separately as needed."
            )

            0
    | [||] -> attach true None
    | [| "attach" |] -> attach false None
    | [| "attach"; selector |] when not (selector.StartsWith("-", StringComparison.Ordinal)) ->
        attach false (Some selector)
    | args when args[0] = "attach" -> complete (Error "Usage: galatea attach [session]")
    | args when args[0] = "backup" -> complete (Error "Usage: galatea backup <destination>")
    | args when args[0] = "restore" -> complete (Error "Usage: galatea restore <source>")
    | args when Array.tryHead args = Some "migrate" ->
        match CliArgs.migrate args with
        | Error reason -> complete (Error reason)
        | Ok options ->
            let directory = AgentDirectory.defaultPath ()

            match Maintenance.migrate directory options.oldDirectory options.newDirectory options.dryRun with
            | Error detail -> complete (Error detail)
            | Ok report ->
                printMigration directory report
                0
    | args when Array.tryHead args = Some "debug" ->
        match CliArgs.debugRequest args with
        | Error reason -> complete (Error reason)
        | Ok(session, json) ->
            withShutdown (fun cancellation ->
                withHost
                    false
                    cancellation
                    (CliRequest.withNamedSession session cancellation (fun id ->
                        DebugRequest.run id json Console.Out cancellation))
                |> finish)
    | args when Array.tryHead args = Some "worktrees" ->
        match CliArgs.worktrees args with
        | Ok(request, json) -> worktrees request json
        | Error reason -> complete (Error reason)
    | [| "status" |] -> status false false
    | [| "status"; "--watch" |] -> status true false
    | [| "status"; "--json" |] -> status false true
    | [| "status"; "--json"; "--watch" |]
    | [| "status"; "--watch"; "--json" |] -> status true true
    | args when args[0] = "status" -> complete (Error "Usage: galatea status [--watch] [--json]")
    | [| "delete"; session |] when not (session.StartsWith("-", StringComparison.Ordinal)) ->
        deleteSession session false
    | [| "delete"; "--force"; session |]
    | [| "delete"; session; "--force" |] when not (session.StartsWith("-", StringComparison.Ordinal)) ->
        deleteSession session true
    | args when args[0] = "delete" -> complete (Error "Usage: galatea delete <session> [--force]")
    | [| "list" |] -> listSessions () |> fun work -> work.GetAwaiter().GetResult() |> complete
    | [| "stop" |] -> stop None |> fun work -> work.GetAwaiter().GetResult() |> complete
    | [| "stop"; selector |] when not (selector.StartsWith("-", StringComparison.Ordinal)) ->
        stop (Some selector) |> fun work -> work.GetAwaiter().GetResult() |> complete
    | args when args[0] = "stop" -> complete (Error "Usage: galatea stop [session]")
    | [| "host" |] -> host false
    | [| "host"; "--background" |] -> host true
    | args when args |> Array.exists (fun arg -> arg.StartsWith("-", StringComparison.Ordinal)) ->
        match CliArgs.parse (Directory.GetCurrentDirectory()) args with
        | Error reason -> complete (Error reason)
        | Ok(CliInvocation.Attach selection) -> interactive (fun () -> attachSelected selection)
        | Ok(CliInvocation.Print options) -> print options
    | _ ->
        usage Console.Error
        1

[<EntryPoint>]
let main arguments =
    try
        match Galatea.Avatar.WorkerProcess.tryRun arguments with
        | Some result -> result
        | None -> run arguments
    // boundary: Process entry point reports fatal or unhandled exceptions and exits with code 2.
    with error ->
        Console.Error.WriteLine($"galatea: {error.Message}")
        2
