module Galatea.App.Program

open Galatea.Core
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

let private followPages initialCursor request receive =
    task {
        let mutable cursor = initialCursor
        let mutable first = true
        let mutable outcome = Ok()

        while (first || Option.isSome cursor) && Result.isOk outcome do
            let! reply = request cursor

            match Result.bind (receive first) reply with
            | Ok next ->
                first <- false
                cursor <- next
            | Error detail -> outcome <- Error detail

        return outcome
    }

let private listSessions () =
    withHost true CancellationToken.None (fun connection ->
        let request cursor =
            let query =
                { SessionsQuery.empty with
                    include_ended = true
                    cursor = cursor
                }

            CliRequest.send connection CancellationToken.None (Request.Sessions(CliRequest.id (), query))

        let receive _ =
            function
            | ServerFrame.Reply(_, HostReply.Sessions page) ->
                for entry in page.entries do
                    let session = entry.snapshot

                    Console.WriteLine(
                        "{0}\t{1}\t{2}\t{3}",
                        session.selector,
                        session.state.key,
                        SessionDisplay.listed entry,
                        WorkspaceSnapshot.directory session.workspace |> Option.defaultValue "(none)"
                    )

                Ok page.cursor
            | _ -> Error Response.mismatch

        followPages None request receive)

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

let private shutdownSignals = [ PosixSignal.SIGTERM; PosixSignal.SIGHUP ]

let private withShutdown (work: CancellationToken -> 'value) =
    use shutdown = new CancellationTokenSource()
    use _handlers = ShutdownSignals.register shutdown shutdownSignals
    work shutdown.Token

let private withShutdownAsync (work: CancellationToken -> Task<'value>) =
    task {
        use shutdown = new CancellationTokenSource()
        use _handlers = ShutdownSignals.register shutdown shutdownSignals
        return! work shutdown.Token
    }

let private finish (outcome: Result<unit, string>) =
    match outcome with
    | Ok() -> 0
    | Error detail ->
        Console.Error.WriteLine($"galatea: {detail}")
        2

/// Opens the terminal client on the selected Session in the background host, starting it if needed.
let private attachTerminal setupLaunch (selection: SessionSelection) (initialSetup: SessionSetup) binding =
    let directory = AgentDirectory.defaultPath ()

    let workdir =
        match initialSetup.workdir |> Option.orElse selection.continuationDirectory with
        | Some path -> path.value
        | _ -> Directory.GetCurrentDirectory()

    let connect () =
        connectTerminal (fun () -> withShutdownAsync (connectHost true)) (fun observe connection ->
            task {
                let! selected =
                    withShutdownAsync (fun cancellation ->
                        PrintClient.resolveWith observe connection cancellation selection)

                match selected with
                | Ok(Some detail) when binding <> BindingRequest.empty ->
                    let request =
                        Request.Control(CliRequest.id (), ControlRequest.Bind(detail.session, binding))

                    match! withShutdownAsync (fun ct -> CliRequest.exchange connection ct ct observe request) with
                    | Ok(ServerFrame.Reply(_, HostReply.Accepted _)) -> return Ok(Some detail.session)
                    | Ok _ -> return Error Response.mismatch
                    | Error reason -> return Error reason
                | _ -> return selected |> Result.map (Option.map _.session)
            })

    TerminalClient.runWithStartup
        (SetupCommand.services directory)
        setupLaunch
        (Path.Combine(directory, "tui.json"))
        workdir
        initialSetup
        connect
        CancellationToken.None
    |> _.GetAwaiter().GetResult()
    |> finish

let private print options =
    let output = PrintClient.RunOutput(options.format, Console.Out)

    let outcome =
        withShutdown (fun cancellation ->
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
            |> _.GetAwaiter().GetResult())

    output.Finish outcome
    finish outcome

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
                        let send = CliRequest.send connection cancellation

                        let request cursor =
                            send (Request.HostStatus(CliRequest.id (), cursor, None))

                        let mutable outcome = Ok()
                        let mutable running = true

                        while running && not cancellation.IsCancellationRequested do
                            let pages = ResizeArray<HostStatusSnapshot>()
                            let mutable previous = None

                            let receive first =
                                function
                                | ServerFrame.Reply(_, HostReply.HostStatus snapshot) ->
                                    if json then
                                        pages.Add snapshot

                                        if snapshot.cursor.IsNone then
                                            Console.WriteLine(
                                                Protocol.encodeStatus (
                                                    HostStatusSnapshot.merge (pages[0], Seq.skip 1 pages)
                                                )
                                            )
                                    else
                                        if first then
                                            if watch && not Console.IsOutputRedirected then
                                                Console.Write("\u001b[2J\u001b[H")

                                            printHostStatus snapshot

                                        printStatusSessions previous snapshot.sessions
                                        previous <- snapshot.sessions |> List.tryLast |> Option.map _.session

                                    Ok snapshot.cursor
                                | _ -> Error Response.mismatch

                            let! result = followPages None request receive
                            outcome <- result
                            running <- watch && Result.isOk result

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
            |> _.GetAwaiter().GetResult()
            |> finish

        with :? OperationCanceledException when cancellation.IsCancellationRequested ->
            0)

let private listWorktrees send cursor json =
    let jsonRows = ResizeArray<WorktreeSnapshot>()
    let mutable sealedRows = false

    let receive first =
        function
        | ServerFrame.Reply(_, HostReply.Worktree(WorktreeReply.Listed(rows, next))) ->
            if json then
                jsonRows.AddRange rows

                if next.IsNone then
                    Console.WriteLine(Protocol.encodeWorktreeReply (WorktreeReply.Listed(List.ofSeq jsonRows, None)))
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

                    sealedRows <- sealedRows || row.state = WorktreeState.Sealed

                if next.IsNone && sealedRows then
                    Console.WriteLine("Use galatea worktrees prune to reclaim eligible sealed checkouts.")

            Ok next
        | _ -> Error Response.mismatch

    followPages cursor (WorktreeRequest.List >> send) receive

let private worktrees request json =
    withHost true CancellationToken.None (fun connection ->
        let send request =
            CliRequest.send connection CancellationToken.None (Request.Worktree(Guid.NewGuid().ToString("N"), request))

        match request with
        | WorktreeRequest.List cursor -> listWorktrees send cursor json
        | _ ->
            task {
                match! send request with
                | Ok(ServerFrame.Reply(_, HostReply.Worktree(reply))) when json ->
                    Console.WriteLine(Protocol.encodeWorktreeReply reply)
                    return Ok()
                | Ok(ServerFrame.Reply(_, HostReply.Worktree(WorktreeReply.Applied(wt, target, stat)))) ->
                    Console.WriteLine($"Applied worktree {wt.id} to {target}.")
                    Console.WriteLine(stat)

                    if wt.state = WorktreeState.Reclaimed then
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
    |> _.GetAwaiter().GetResult()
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
    |> _.GetAwaiter().GetResult()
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

        AgentBackend.start Composition.services directory idleExit beforeStart ready shutdown
        |> _.GetAwaiter().GetResult()
        |> finish)

let private usage (output: TextWriter) =
    output.WriteLine
        "Usage: galatea [setup | attach [session] | list | status [--watch] [--json] | delete <session> [--force] | stop [session] | host | backup <destination> | restore <source> | migrate <old-dir> <new-dir> [--dry-run] | auth <action> [absolute-auth-file]]"

    output.WriteLine ""
    output.WriteLine "  galatea                 Start a new conversation in the background host, starting it if needed."

    output.WriteLine
        "                          The background host exits once all clients leave and running work drains."

    output.WriteLine "  galatea attach [session]  Open an existing Session by selector or start a new Session."

    output.WriteLine
        "  galatea setup           Open a new conversation with the setup wizard for a provider, model, and companion."

    output.WriteLine "  galatea -c, --continue   Attach to the most recent open root Session in the working directory."
    output.WriteLine "  galatea -r, --resume <selector>  Attach to a specific Session."
    output.WriteLine "    --provider <name>  --model <id>  --effort <level>  --workdir <dir>  Rebind on --resume."
    output.WriteLine "    --fork              Copy the Session selected by --continue or --resume into a new Session."
    output.WriteLine "    -n, --name <title>  Name a new Session or fork."
    output.WriteLine "  galatea -w, --worktree   Open a new draft for a managed Git worktree."
    output.WriteLine "    --add-dir <dir>       Add a read-write directory."
    output.WriteLine "    --add-dir-ro <dir>    Add a read-only directory."

    output.WriteLine
        $"    Use these repeatable flags for a new interactive or headless Session, including with --worktree. Limit {ClientLimits.maxExtraDirs} total."

    output.WriteLine
        "    Relative paths use the launch directory. With headless --continue or --resume, the flags replace all extra directories. Omit both flags to keep the saved directories."

    output.WriteLine "  Interactive and print options"
    output.WriteLine "    --permission-mode plan|default|bypass  --escalation auto|ask|deny"

    output.WriteLine "  galatea -p, --print [prompt]  Run one turn on the shared host. Reads redirected UTF-8 input."

    output.WriteLine
        "    --output-format text|json|stream-json  Print text (default), one result, or wire notifications."

    output.WriteLine "    --command-id <store/key>  Reuse this identity on retry."
    output.WriteLine "    --json-schema <json>  Require the final assistant reply to match this JSON Schema."
    output.WriteLine "                          JSON output includes the validated value as structured_output."

    output.WriteLine "    --continue or --resume <selector>       Use an existing Session for this turn."
    output.WriteLine "    --workdir <dir>  Override the working directory or the directory searched by --continue."

    output.WriteLine
        "    --worktree      Create a managed Git worktree for a new Session. Requires starting without -c or -r."

    output.WriteLine "    --provider <name>  --model <id>  --effort <level>  --max-budget <tokens>"

    output.WriteLine "    --profile <name>  Use a saved profile for the new Session."

    output.WriteLine "    --system-prompt <text>  Replace the system prompt for the new Session."

    output.WriteLine "    --append-system-prompt <text>  Add instructions to the standard prompt for the new Session."

    output.WriteLine "    Use --system-prompt=<text> or --append-system-prompt=<text> if the text starts with a dash."

    output.WriteLine
        "    --tools <names>  Restrict tools to a comma-separated list. Pass an empty string to disable all tools."

    output.WriteLine "  galatea pending-apply     Inspect a checkout apply with the host stopped."
    output.WriteLine "  galatea reconcile-apply <claim-id>   Release a manually verified checkout apply."
    output.WriteLine "  galatea pending-edits     List outstanding edits with the host stopped."
    output.WriteLine "  galatea reconcile-edit <task-id> <sha256|missing>   Confirm the inspected file state offline."
    output.WriteLine "  galatea new-command       Allocate a store-scoped ID for a script."
    output.WriteLine "  galatea result [--input] <store/key>   Read a submitted answer without running the model."
    output.WriteLine "  galatea resume-run <store/input>       Resume a held submission."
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

    output.WriteLine "  galatea host [--background]  Run the shared host. Ctrl+C stops a foreground host."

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
    let printSessionMoves () =
        for session in report.sessions do
            let identity = session.identity

            for oldPath, newPath in Option.toList session.workspace do
                Console.WriteLine($"    {identity}: {oldPath} -> {newPath}")

            for oldPath, newPath in session.remappedExtraDirs do
                Console.WriteLine($"    {identity} extra directory: {oldPath} -> {newPath}")

    if report.dryRun then
        if report.sessions.IsEmpty && report.memory.IsEmpty then
            Console.WriteLine($"Dry run: no Sessions or workspace memory matched {report.oldDirectory}.")
        else
            Console.WriteLine(
                $"Dry run: would migrate workspace paths from {report.oldDirectory} to {report.newDirectory}."
            )

            Console.WriteLine($"  Sessions to update: {report.sessions.Length}")
            printSessionMoves ()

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
        printSessionMoves ()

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
    let attach setupLaunch selection initialSetup binding =
        if Console.IsInputRedirected || Console.IsOutputRedirected then
            finish (Error "Use galatea -p for non-interactive runs.")
        else
            attachTerminal setupLaunch selection initialSetup binding

    match CliArgs.command arguments with
    | Error detail -> finish (Error detail)
    | Ok CliInvocation.Help ->
        usage Console.Out
        0
    | Ok CliInvocation.Usage ->
        usage Console.Error
        1
    | Ok(CliInvocation.Open setup) ->
        attach SetupLaunch.WhenUnconfigured SessionSelection.New setup BindingRequest.empty
    | Ok CliInvocation.Setup -> attach SetupLaunch.Always SessionSelection.New SessionSetup.empty BindingRequest.empty
    | Ok(CliInvocation.Attach(selection, binding)) -> attach SetupLaunch.Manual selection SessionSetup.empty binding
    | Ok(CliInvocation.Print options) -> print options
    | Ok CliInvocation.NewCommand ->
        withShutdown (fun ct ->
            withHost true ct (fun connection ->
                task {
                    match! CliRequest.read connection ct with
                    | Ok(ServerFrame.Event(HostEvent.Host host)) ->
                        Console.WriteLine(host.storeId + "/" + CliRequest.id ())
                        return Ok()
                    | Ok _ -> return Error Response.mismatch
                    | Error reason -> return Error reason
                })
            |> _.GetAwaiter().GetResult())
        |> finish
    | Ok(CliInvocation.Result(storeId, request)) ->
        withShutdown (fun ct ->
            withHost true ct (fun connection -> PrintClient.resultOf storeId request connection ct Console.Out)
            |> _.GetAwaiter().GetResult())
        |> finish
    | Ok(CliInvocation.Auth(action, path)) -> AuthCommands.run action path |> finish
    | Ok CliInvocation.PendingApply ->
        Maintenance.pendingApply (AgentDirectory.defaultPath ())
        |> Result.map (
            Option.iter (fun (claim, id, path) ->
                let escaped = System.Text.Json.JsonEncodedText.Encode(path: string)
                Console.WriteLine($"{claim}\t{id}\t{escaped}"))
        )
        |> finish
    | Ok(CliInvocation.ReconcileApply claim) ->
        Maintenance.reconcileApply (AgentDirectory.defaultPath ()) claim |> finish
    | Ok CliInvocation.PendingEdits ->
        Maintenance.pendingEdits (AgentDirectory.defaultPath ())
        |> Result.map (
            List.iter (fun (id, path) ->
                let escaped = System.Text.Json.JsonEncodedText.Encode(path: string)
                Console.WriteLine($"{id}\t{escaped}"))
        )
        |> finish
    | Ok(CliInvocation.ReconcileEdit(id, expected)) ->
        Maintenance.reconcileEdit (AgentDirectory.defaultPath ()) id expected |> finish
    | Ok(CliInvocation.Backup destination) ->
        match Maintenance.backup (AgentDirectory.defaultPath ()) destination with
        | Error detail -> finish (Error detail)
        | Ok() ->
            Console.WriteLine($"Backup saved to {Path.GetFullPath destination}.")
            Console.WriteLine("It includes every Session's history and Session files.")

            Console.WriteLine(
                "Workspace files, configuration, credentials, packages, and user AGENTS.md require separate backups."
            )

            0
    | Ok(CliInvocation.Restore source) ->
        let directory = AgentDirectory.defaultPath ()

        match Maintenance.restore directory source with
        | Error detail -> finish (Error detail)
        | Ok() ->
            Console.WriteLine($"Backup restored to {directory}.")

            Console.WriteLine("Host startup settles interrupted work without replaying external operations.")

            Console.WriteLine(
                "Configure providers and tools in {0} before resuming work.",
                Path.Combine(directory, "config.json")
            )

            Console.WriteLine(
                "Rebind each restored Session with galatea -r <session> --provider <name>. Add --workdir <path> for a root workspace."
            )

            Console.WriteLine(
                "Restore workspace files, credentials, packages, and user AGENTS.md separately as needed."
            )

            0
    | Ok(CliInvocation.Migrate options) ->
        let directory = AgentDirectory.defaultPath ()

        match Maintenance.migrate directory options.oldDirectory options.newDirectory options.dryRun with
        | Error detail -> finish (Error detail)
        | Ok report ->
            printMigration directory report
            0
    | Ok(CliInvocation.Worktrees(request, json)) -> worktrees request json
    | Ok(CliInvocation.Status(watch, json)) -> status watch json
    | Ok(CliInvocation.Delete(session, force)) -> deleteSession session force
    | Ok CliInvocation.List -> listSessions().GetAwaiter().GetResult() |> finish
    | Ok(CliInvocation.Stop selector) -> (stop selector).GetAwaiter().GetResult() |> finish
    | Ok(CliInvocation.Host background) -> host background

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
