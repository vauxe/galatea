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
            | Some finish -> do! LocalClient.relayAndDrain finish workdir connection input Console.Out cancellation
            | None -> do! LocalClient.relay workdir connection input Console.Out cancellation
        else
            do!
                TerminalClient.run
                    (Path.Combine(directory, "tui.json"))
                    workdir
                    ("session-" + Guid.NewGuid().ToString("N"))
                    connection
                    cancellation
    }

let private attach () =
    task {
        let directory = AgentDirectory.defaultPath ()
        let! connection = Connection.Attach(directory, CancellationToken.None)
        let mutable failure = None

        try
            do! runClient directory connection None CancellationToken.None
        with error ->
            failure <- Some error.Message

        do! connection.Close()
        return failure |> Option.map Error |> Option.defaultValue (Ok())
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
                AgentHost.start directory shutdown.Token
            else
                AgentHost.standalone
                    directory
                    (fun _ ->
                        InProcessTransport.create (fun connection finish token ->
                            runClient directory connection (Some finish) token))
                    shutdown.Token

        match execution.GetAwaiter().GetResult() with
        | Ok true -> 0
        | Ok false ->
            eprintfn "galatea: another process owns this store. Use galatea open to attach to a shared host."
            75
        | Error detail ->
            eprintfn "galatea: %s" detail
            2
    finally
        signals |> List.iter _.Dispose()
        Console.CancelKeyPress.RemoveHandler cancel

let private run arguments =
    let complete =
        function
        | Ok() -> 0
        | Error detail ->
            eprintfn "galatea: %s" detail
            2

    match arguments with
    | [| "auth"; action |] -> AuthCommands.run action None
    | [| "auth"; action; path |] -> AuthCommands.run action (Some path)
    | [| "backup"; destination |] -> Maintenance.backup (AgentDirectory.defaultPath ()) destination |> complete
    | [| "restore"; source |] -> Maintenance.restore (AgentDirectory.defaultPath ()) source |> complete
    | [||] -> host false
    | [| "open" |] -> attach () |> fun work -> work.GetAwaiter().GetResult() |> complete
    | [| "serve" |] -> host true
    | [| "serve"; "--idle-exit" |]
    | [| "serve"; "--detach" |]
    | [| "serve"; "--idle-exit"; "--detach" |] ->
        complete (
            Error "Automatic detachment and idle exit are no longer supported. Run galatea serve in the foreground."
        )
    | _ ->
        eprintfn
            "Usage: galatea [open | serve | backup <destination> | restore <source> | auth <login|consent|status|models|logout> [absolute-auth-file]]"

        1

[<EntryPoint>]
let main arguments =
    match ShellWorkerProcess.tryRun arguments with
    | Some result -> result
    | None ->
        try
            match OwnedProcess.tryRun arguments with
            | Some result -> result
            | None ->
                match Galatea.Avatar.WorkerProcess.tryRun arguments with
                | Some result -> result
                | None -> run arguments
        with error ->
            eprintfn "galatea: %s" error.Message
            2
