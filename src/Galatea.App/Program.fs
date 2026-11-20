module Galatea.App.Program

open System
open System.IO
open System.Threading
open System.Runtime.InteropServices
open Galatea.Tui
open Galatea.App

let private runClient directory connection finishInput cancellation =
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
                    ("session-" + Guid.NewGuid().ToString("N"))
                    connection
                    cancellation

    }

let private attach instance =
    task {
        let directory = AgentDirectory.defaultPath ()
        let! connection = HttpClientConnection.Attach(directory, instance, CancellationToken.None)

        match connection with
        | Error detail -> return Error detail
        | Ok connection ->
            let! outcome =
                task {
                    try
                        return! runClient directory connection None CancellationToken.None
                    // boundary: Attached client captures runtime failure so connection.Close() still runs before returning.
                    with error ->
                        return Error error.Message
                }

            do! connection.Close()
            return outcome
    }

let private host shared =
    let directory = AgentDirectory.defaultPath ()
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
        let execution =
            if shared then
                AgentBackend.start
                    Composition.services
                    directory
                    (fun () ->
                        eprintfn "Shared host ready. Application data: %s" directory
                        eprintfn "Attach with galatea open using the same user and GALATEA_HOME."
                        eprintfn "Keep this terminal open. Ctrl+C stops the host and its running work.")
                    shutdown.Token
            else
                AgentBackend.standalone
                    Composition.services
                    directory
                    (fun config ->
                        if
                            config.model.kind = ProviderKind.Stub
                            && (Console.IsInputRedirected || Console.IsOutputRedirected)
                        then
                            eprintfn "Demo echo is active; it repeats input and does not choose tools."

                            eprintfn
                                "Configure a real model in %s, then restart Galatea."
                                (Path.Combine(directory, "config.json"))

                        InProcessTransport.create (fun connection finish token ->
                            runClient directory connection (Some finish) token))
                    shutdown.Token

        match execution.GetAwaiter().GetResult() with
        | Ok() -> 0
        | Error detail ->
            eprintfn "galatea: %s" detail
            2
    finally
        signals |> List.iter _.Dispose()
        Console.CancelKeyPress.RemoveHandler cancel

let private usage (output: TextWriter) =
    output.WriteLine
        "Usage: galatea [open [instance] | serve | backup <destination> | restore <source> | auth <action> [absolute-auth-file]]"

    output.WriteLine ""
    output.WriteLine "  galatea          Start a conversation and its backend. Exiting stops its work."
    output.WriteLine "  galatea serve    Start a shared host in the foreground. Ctrl+C stops its work."
    output.WriteLine "  galatea open [instance]  Attach to a shared host. Exiting leaves the host running."
    output.WriteLine "                           With several shared hosts, name one by its instance prefix."
    output.WriteLine "  galatea backup <destination>  Back up the store while its backend is stopped."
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
    output.WriteLine "Redirected input/output uses the script interface; diagnostics go to stderr."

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
    | [||] -> host false
    | [| "open" |] -> attach None |> fun work -> work.GetAwaiter().GetResult() |> complete
    | [| "open"; instance |] -> attach (Some instance) |> fun work -> work.GetAwaiter().GetResult() |> complete
    | [| "serve" |] -> host true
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
