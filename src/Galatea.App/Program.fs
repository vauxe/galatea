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
            return!
                TerminalClient.run
                    (Path.Combine(directory, "tui.json"))
                    workdir
                    (selector
                     |> Option.defaultWith (fun () -> "session-" + Guid.NewGuid().ToString("N")))
                    connection
                    cancellation
    }

/// Runs `work` with an attached connection to the background host, starting the host when `start` is set.
let private withHost start (work: IClientConnection -> Task<Result<unit, string>>) =
    task {
        let directory = AgentDirectory.defaultPath ()

        let! endpoint =
            if start then
                Supervisor.ensure directory CancellationToken.None
            else
                Task.FromResult(
                    Supervisor.running directory
                    |> Result.bind (function
                        | Some endpoint -> Ok endpoint
                        | None -> Error "No background host is running.")
                )

        match endpoint with
        | Error detail -> return Error detail
        | Ok endpoint ->
            match! HttpClientConnection.AttachEndpoint(directory, endpoint, CancellationToken.None) with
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
    withHost true (fun connection ->
        runClient (AgentDirectory.defaultPath ()) selector connection None CancellationToken.None)

/// Sends one request and waits for its correlated reply.
let private request (connection: IClientConnection) (request: Request) =
    task {
        use stop = new CancellationTokenSource()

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

        // The POST reply shares the event queue with initial Session snapshots.
        try
            match! connection.Send(request, stop.Token) with
            | Error problem -> return Error problem.text
            | Ok() -> return! receiving
        finally
            stop.Cancel()
    }

let private listSessions () =
    withHost true (fun connection ->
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

                match! request connection query with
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
    withHost false (fun connection ->
        task {
            match selector with
            | None ->
                match! request connection (Request.QuitAgent(Guid.NewGuid().ToString("N"))) with
                | Error detail -> return Error detail
                | Ok _ ->
                    printfn "The background host is stopping; its running work is cancelled."
                    return Ok()
            | Some selector ->
                let control =
                    Request.Control(Guid.NewGuid().ToString("N"), ControlRequest.Cancel selector)

                match! request connection control with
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
        if OperatingSystem.IsWindows() then
            []
        else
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

let private host background =
    let directory = AgentDirectory.defaultPath ()

    withShutdown (fun shutdown ->
        match BackendDiscovery.claimSupervisor directory with
        | Error detail ->
            eprintfn "galatea: %s" detail
            2
        | Ok claim ->
            use _claim = claim

            if background then
                Supervisor.detach directory

            let ready () =
                if not background then
                    eprintfn "Host ready. Application data: %s" directory
                    eprintfn "Run galatea in another terminal to attach. Ctrl+C stops the host and its running work."

            let idleExit = if background then Some Supervisor.idleExit else None
            finish (AgentBackend.start Composition.services directory idleExit ready shutdown))

/// Redirected streams run a headless host in this process; exiting waits for accepted work.
let private headless () =
    let directory = AgentDirectory.defaultPath ()

    withShutdown (fun shutdown ->
        AgentBackend.standalone
            Composition.services
            directory
            (fun config ->
                if config.model.kind = ProviderKind.Stub then
                    eprintfn "Demo echo is active; it repeats input and does not choose tools."

                    eprintfn
                        "Configure a real model in %s, then restart Galatea."
                        (Path.Combine(directory, "config.json"))

                InProcessTransport.create (fun connection finish token ->
                    runClient directory None connection (Some finish) token))
            shutdown
        |> finish)

let private usage (output: TextWriter) =
    output.WriteLine
        "Usage: galatea [attach [session] | list | stop [session] | host | backup <destination> | restore <source> | auth <action> [absolute-auth-file]]"

    output.WriteLine ""
    output.WriteLine "  galatea                 Start a new conversation in the background host, starting it if needed."
    output.WriteLine "                          Leaving keeps the host running; it exits after five idle minutes."

    output.WriteLine
        "  galatea attach [session]  Open the terminal client on an existing Session (a selector from list)."

    output.WriteLine "  galatea list            List Sessions: selector, state, title, and working directory."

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

    output.WriteLine "The default model only echoes input. In the terminal UI, type /settings for a real model."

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

            printfn
                "Interrupted work is settled when a host first runs each Session; external operations are not replayed."

            printfn "Configure providers and tools in %s before resuming work." (Path.Combine(directory, "config.json"))
            printfn "Restore workspace files, credentials, packages, and user AGENTS.md separately as needed."
            0
    | [||] when Console.IsInputRedirected || Console.IsOutputRedirected -> headless ()
    | [||] -> attach None |> fun work -> work.GetAwaiter().GetResult() |> complete
    | [| "attach" |] -> attach None |> fun work -> work.GetAwaiter().GetResult() |> complete
    | [| "attach"; selector |] -> attach (Some selector) |> fun work -> work.GetAwaiter().GetResult() |> complete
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
        match OwnedProcess.tryRun arguments with
        | Some result -> result
        | None ->
            match Galatea.Avatar.WorkerProcess.tryRun arguments with
            | Some result -> result
            | None -> run arguments
    // boundary: Process entry point reports fatal or unhandled exceptions and exits with code 2.
    with error ->
        eprintfn "galatea: %s" (ProviderErrors.describeException error)
        2
