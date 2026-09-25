module Galatea.App.Program

open System
open System.IO
open System.Threading
open System.Runtime.InteropServices
open Galatea.Tui
open Galatea.App

let private client request relay =
    task {
        let directory = AgentDirectory.defaultPath ()
        let workdir = Directory.GetCurrentDirectory()

        let! connection =
            Connection.Connect(
                Path.Combine(directory, "clients.socket"),
                workdir,
                HostProcess.startInfo,
                CancellationToken.None
            )

        let mutable failure = None

        try
            match request, relay with
            | Some json, _ ->
                let! result = TerminalClient.request connection 1_048_576 json CancellationToken.None

                match result with
                | Ok response -> printfn "%s" response
                | Error detail -> failure <- Some detail
            | None, true ->
                use input = Console.OpenStandardInput()
                do! LocalClient.relay connection input Console.Out CancellationToken.None
            | None, false ->
                do!
                    TerminalClient.run
                        (Path.Combine(directory, "tui.json"))
                        workdir
                        ("session-" + Guid.NewGuid().ToString("N"))
                        connection
                        CancellationToken.None
        with error ->
            failure <- Some error.Message

        do! connection.Close()

        return
            match failure with
            | None -> Ok()
            | Some detail -> Error detail
    }

let private serve idleExit detach =
    let directory = AgentDirectory.defaultPath ()
    AgentDirectory.initialize directory

    use detached =
        if detach then
            HostProcess.detach directory
        else
            { new IDisposable with
                member _.Dispose() = () }

    use shutdown = new CancellationTokenSource()

    let cancel =
        ConsoleCancelEventHandler(fun _ event ->
            event.Cancel <- true
            shutdown.Cancel())

    Console.CancelKeyPress.AddHandler cancel

    let termination =
        if OperatingSystem.IsWindows() then
            None
        else
            Some(
                PosixSignalRegistration.Create(
                    PosixSignal.SIGTERM,
                    fun context ->
                        context.Cancel <- true
                        shutdown.Cancel()
                )
            )

    try
        match
            AgentHost.start directory idleExit shutdown.Token
            |> fun task -> task.GetAwaiter().GetResult()
        with
        | Ok true -> 0
        | Ok false ->
            if not detach then
                eprintfn "galatea: another backend owns this store."

            75
        | Error detail ->
            eprintfn "galatea: %s" detail
            2
    finally
        termination |> Option.iter _.Dispose()
        Console.CancelKeyPress.RemoveHandler cancel

let private run arguments =
    let complete =
        function
        | Ok() -> 0
        | Error detail ->
            eprintfn "galatea: %s" detail
            2

    match arguments with
    | [| "backup"; destination |] -> Maintenance.backup (AgentDirectory.defaultPath ()) destination |> complete
    | [| "restore"; source |] -> Maintenance.restore (AgentDirectory.defaultPath ()) source |> complete
    | [||] when Console.IsInputRedirected || Console.IsOutputRedirected ->
        complete (Error "The terminal client needs an interactive terminal. Use open for JSONL or --request <json>.")
    | [||] -> client None false |> fun task -> task.GetAwaiter().GetResult() |> complete
    | [| "open" |] -> client None true |> fun task -> task.GetAwaiter().GetResult() |> complete
    | [| "--request"; json |] ->
        client (Some json) false
        |> fun task -> task.GetAwaiter().GetResult() |> complete
    | [| "serve" |] -> serve false false
    | [| "serve"; "--idle-exit" |] -> serve true false
    | [| "serve"; "--idle-exit"; "--detach" |] -> serve true true
    | _ ->
        eprintfn
            "Usage: galatea [open | serve [--idle-exit] | --request <json> | backup <destination> | restore <source>]"

        1

[<EntryPoint>]
let main arguments =
    match ShellWorkerProcess.tryRun arguments with
    | Some result -> result
    | None ->
        try
            run arguments
        with error ->
            eprintfn "galatea: %s" error.Message
            2
