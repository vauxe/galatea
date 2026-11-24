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

let private runClient directory selector connection finishInput cancellation =
    task {
        let workdir = Directory.GetCurrentDirectory()

        if Console.IsInputRedirected || Console.IsOutputRedirected then
            use input = Console.OpenStandardInput()

            match finishInput with
            | Some finish -> return! ScriptClient.relayAndDrain finish workdir connection input Console.Out cancellation
            | None -> return! ScriptClient.relay workdir connection input Console.Out cancellation
        else
            return! TerminalClient.run (Path.Combine(directory, "tui.json")) workdir selector connection cancellation
    }

/// Runs `work` with an attached connection to the background host, starting the host when `start` is set.
let private withHost start cancellation (work: IClientConnection -> Task<Result<unit, string>>) =
    task {
        let directory = AgentDirectory.defaultPath ()

        let! socketPath =
            if start then
                Supervisor.ensure directory cancellation
            else
                Task.FromResult(Supervisor.running directory)

        match socketPath with
        | Error detail -> return Error detail
        | Ok path ->
            match! SocketClientConnection.Attach(directory, path, cancellation) with
            | Error detail -> return Error detail
            | Ok connection ->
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

let private attach selector =
    withHost true CancellationToken.None (fun connection ->
        runClient (AgentDirectory.defaultPath ()) selector connection None CancellationToken.None)

/// Sends one request and waits for its correlated reply.
let private request (connection: IClientConnection) cancellation (request: Request) =
    task {
        use stop =
            CancellationTokenSource.CreateLinkedTokenSource(cancellation: CancellationToken)

        let receiving =
            task {
                try
                    let mutable reply = None

                    while reply.IsNone do
                        match! connection.Read stop.Token with
                        | None -> reply <- Some(Error "The host closed the connection.")
                        | Some(Error detail) -> reply <- Some(Error detail)
                        | Some(Ok(Notification.Problem problem)) when problem.id = Some(Request.id request) ->
                            reply <- Some(Error problem.text)
                        | Some(Ok notification) when Response.matches request notification ->
                            reply <- Some(Ok notification)
                        | Some(Ok _) -> ()

                    return reply.Value
                with :? OperationCanceledException when stop.IsCancellationRequested ->
                    return Error "The request was cancelled."
            }

        // Read while sending so initial snapshots cannot block the connection.
        try
            match! connection.Send(request, stop.Token) with
            | Error problem -> return Error problem.text
            | Ok() -> return! receiving
        finally
            stop.Cancel()
    }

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
                            cursor = cursor }
                    )

                match! request connection CancellationToken.None query with
                | Error detail -> outcome <- Some(Error detail)
                | Ok(Notification.Sessions(_, page)) ->
                    for entry in page.entries do
                        let session = entry.snapshot

                        printfn
                            "%s\t%s\t%s\t%s"
                            session.selector
                            session.state.key
                            (SessionDisplay.snapshot session)
                            session.binding.workdir

                    cursor <- page.cursor

                    if cursor.IsNone then
                        outcome <- Some(Ok())
                | Ok other -> outcome <- Some(Error $"Unexpected reply: %A{other}")

            return outcome.Value
        })

let private stop selector =
    withHost false CancellationToken.None (fun connection ->
        task {
            match selector with
            | None ->
                match! request connection CancellationToken.None (Request.QuitAgent(Guid.NewGuid().ToString("N"))) with
                | Error detail -> return Error detail
                | Ok _ ->
                    printfn "The background host is stopping; its running work is cancelled."
                    return Ok()
            | Some selector ->
                let control =
                    Request.Control(Guid.NewGuid().ToString("N"), ControlRequest.Cancel selector)

                match! request connection CancellationToken.None control with
                | Error detail -> return Error detail
                | Ok _ ->
                    printfn "Stopped the work of %s." selector
                    return Ok()
        })

/// Runs `work` with a token that Ctrl+C, SIGTERM, and SIGHUP cancel, so shutdown is orderly.
let private withShutdown (work: CancellationToken -> int) =
    use shutdown = new CancellationTokenSource()

    let cancel =
        ConsoleCancelEventHandler(fun _ event ->
            event.Cancel <- true
            shutdown.Cancel())

    Console.CancelKeyPress.AddHandler cancel

    let signals =
        [ PosixSignal.SIGTERM; PosixSignal.SIGHUP ]
        |> List.map (fun signal ->
            PosixSignalRegistration.Create(
                signal,
                fun context ->
                    context.Cancel <- true
                    shutdown.Cancel()
            ))

    try
        work shutdown.Token
    finally
        signals |> List.iter _.Dispose()
        Console.CancelKeyPress.RemoveHandler cancel

let private finish (execution: Task<Result<unit, string>>) =
    match execution.GetAwaiter().GetResult() with
    | Ok() -> 0
    | Error detail ->
        eprintfn "galatea: %s" detail
        2

let private printHostStatus (status: HostStatusSnapshot) =
    let uptime = TimeSpan.FromMilliseconds(float status.uptime_ms).ToString("c")

    printfn
        "Host PID %d | uptime %s | clients %d | leaf slots %d/%d (%d pending) | storage db %d B, wal %d B, sessions %d B"
        status.pid
        uptime
        status.connected_clients
        status.leaf_tasks_running
        status.leaf_tasks_limit
        status.leaf_tasks_pending
        status.db_bytes
        status.wal_bytes
        status.sessions_dir_bytes

    let ids = status.sessions |> List.map _.session |> Set.ofList

    let byParent =
        status.sessions
        |> List.groupBy (fun session -> session.parent |> Option.filter ids.Contains)
        |> Map.ofList

    let rec print indent (session: HostSessionStatus) =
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

        printfn
            "%s%s | %s | %s | steps %d%s | tokens %d%s | %s"
            indent
            identity
            session.state.key
            session.model
            session.turn_steps
            failures
            session.tokens_charged
            budget
            session.workdir

        let childIndent = indent + "  "

        for task in session.tasks do
            let elapsed =
                task.elapsed_ms
                |> Option.map (fun value -> $" | %d{value} ms")
                |> Option.defaultValue ""

            printfn "%s%s | %s | %s%s" childIndent task.task_id task.name task.state.key elapsed

        for child in Map.tryFind (Some session.session) byParent |> Option.defaultValue [] do
            print childIndent child

    for root in Map.tryFind None byParent |> Option.defaultValue [] do
        print "" root

let private status watch json =
    withShutdown (fun cancellation ->
        try
            withHost false cancellation (fun connection ->
                task {
                    try
                        let mutable outcome = Ok()
                        let mutable running = true

                        while running && not cancellation.IsCancellationRequested do
                            let query = Request.HostStatus(Guid.NewGuid().ToString("N"))

                            match! request connection cancellation query with
                            | Ok(Notification.HostStatus(_, snapshot)) ->
                                if json then
                                    printfn "%s" (Protocol.encodeStatus snapshot)
                                else
                                    if watch && not Console.IsOutputRedirected then
                                        Console.Write("\u001b[2J\u001b[H")

                                    printHostStatus snapshot

                                if watch then
                                    do! Task.Delay(TimeSpan.FromSeconds 1., cancellation)
                                else
                                    running <- false
                            | Ok reply ->
                                outcome <- Error $"Unexpected reply: %A{reply}"
                                running <- false
                            | Error detail ->
                                outcome <- Error detail
                                running <- false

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

let private deleteSession selector force =
    withHost true CancellationToken.None (fun connection ->
        task {
            let command = Request.DeleteSession(Guid.NewGuid().ToString("N"), selector, force)

            match! request connection CancellationToken.None command with
            | Ok(Notification.Deleted(_, _, count)) ->
                printfn "Deleted %s (%d Session(s) removed)." selector count
                return Ok()
            | Ok reply -> return Error $"Unexpected reply: %A{reply}"
            | Error detail -> return Error detail
        })
    |> finish

let private host background =
    let directory = AgentDirectory.defaultPath ()

    withShutdown (fun shutdown ->
        let beforeStart () =
            if background then
                Supervisor.detach directory

        let ready () =
            if not background then
                eprintfn "Host ready. Application data: %s" directory
                eprintfn "Run galatea in another terminal to attach. Ctrl+C stops the host and its running work."

        let idleExit = if background then Some Supervisor.idleExit else None
        finish (AgentBackend.start Composition.services directory idleExit beforeStart ready shutdown))

/// Redirected streams run a headless host in this process; exiting waits for accepted work.
let private headless () =
    let directory = AgentDirectory.defaultPath ()

    withShutdown (fun shutdown ->
        AgentBackend.standalone
            Composition.services
            directory
            (fun config ->
                if config.model.IsNone then
                    eprintfn
                        "No model is configured. Choose a provider and model in %s."
                        (Path.Combine(directory, "config.json"))

                InProcessTransport.create (fun connection finish token ->
                    runClient directory None connection (Some finish) token))
            shutdown
        |> finish)

let private usage (output: TextWriter) =
    output.WriteLine
        "Usage: galatea [attach [session] | list | status [--watch] [--json] | delete <session> [--force] | stop [session] | host | backup <destination> | restore <source> | auth <action> [absolute-auth-file]]"

    output.WriteLine ""
    output.WriteLine "  galatea                 Start a new conversation in the background host, starting it if needed."
    output.WriteLine "                          Leaving keeps the host running; it exits after five idle minutes."

    output.WriteLine
        "  galatea attach [session]  Open the terminal client on an existing Session (a selector from list)."

    output.WriteLine "  galatea list            List Sessions: selector, state, title, and working directory."
    output.WriteLine "  galatea status [--watch] [--json]  Inspect the running host and its open Sessions."

    output.WriteLine
        "  galatea delete <session> [--force]  Delete a Session and its descendants. --force closes active work first."

    output.WriteLine
        "  galatea stop [session]  Stop a Session's running work, or stop the background host and all its work."

    output.WriteLine
        "  galatea host            Run the host in this terminal instead of the background. Ctrl+C stops it."

    output.WriteLine "  galatea backup <destination>  Back up the store while no host runs."
    output.WriteLine "  galatea restore <source>      Restore into a new GALATEA_HOME directory that does not exist."
    output.WriteLine ""
    output.WriteLine "ChatGPT authentication actions:"
    output.WriteLine "  login    Sign in; SSH and headless Linux sessions show forwarding instructions."
    output.WriteLine "  consent  Request ChatGPT plan permission for a registration."
    output.WriteLine "  status   Show the selected account and plan permission."
    output.WriteLine "  models   List available models without inference."
    output.WriteLine "  logout   Revoke the session and clear local tokens."
    output.WriteLine "Use the same absolute-auth-file argument for commands on a separate registration."
    output.WriteLine "Stop running backends before login, consent, or logout."
    output.WriteLine ""
    output.WriteLine "Configuration: ~/.galatea/config.json; set GALATEA_HOME to an absolute directory to change it."

    output.WriteLine "In the terminal UI, type /config to choose a provider and model."

    output.WriteLine
        "Set API-key environment variables before starting the backend; .env files are not loaded automatically."

    output.WriteLine "After changing backend configuration or credentials, restart the backend."
    output.WriteLine "Type / in the terminal UI for commands and Help."
    output.WriteLine "Redirected input/output runs a headless host for the script interface; diagnostics go to stderr."
    output.WriteLine "galatea attach with redirected input/output relays the script interface to the background host."

let private run arguments =
    let complete =
        function
        | Ok() -> 0
        | Error detail ->
            eprintfn "galatea: %s" detail
            2

    match arguments with
    | [| "--help" |]
    | [| "-h" |]
    | [| "help" |]
    | [| "auth" |]
    | [| "auth"; "--help" |]
    | [| "auth"; "-h" |] ->
        usage Console.Out
        0
    | [| "auth"; action |] -> AuthCommands.run action None |> complete
    | [| "auth"; action; path |] -> AuthCommands.run action (Some path) |> complete
    | [| "backup"; destination |] ->
        match Maintenance.backup (AgentDirectory.defaultPath ()) destination with
        | Error detail -> complete (Error detail)
        | Ok() ->
            printfn "Backup saved to %s." (Path.GetFullPath destination)
            printfn "It includes every Session's history and Session files."

            printfn
                "Workspace files, configuration, credentials, packages, and user AGENTS.md require separate backups."

            0
    | [| "restore"; source |] ->
        let directory = AgentDirectory.defaultPath ()

        match Maintenance.restore directory source with
        | Error detail -> complete (Error detail)
        | Ok() ->
            printfn "Backup restored to %s." directory

            printfn "Host startup settles interrupted work without replaying external operations."

            printfn "Configure providers and tools in %s before resuming work." (Path.Combine(directory, "config.json"))
            printfn "Restore workspace files, credentials, packages, and user AGENTS.md separately as needed."
            0
    | [||] when Console.IsInputRedirected || Console.IsOutputRedirected -> headless ()
    | [||] -> attach None |> fun work -> work.GetAwaiter().GetResult() |> complete
    | [| "attach" |] -> attach None |> fun work -> work.GetAwaiter().GetResult() |> complete
    | [| "attach"; selector |] -> attach (Some selector) |> fun work -> work.GetAwaiter().GetResult() |> complete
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
    | [| "stop"; selector |] -> stop (Some selector) |> fun work -> work.GetAwaiter().GetResult() |> complete
    | [| "host" |] -> host false
    | [| "host"; "--background" |] -> host true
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
        eprintfn "galatea: %s" (ProviderErrors.describeException error)
        2
