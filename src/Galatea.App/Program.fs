module Galatea.App.Program

open System
open System.IO
open System.Diagnostics
open Galatea.Tui
open System.Threading
open Galatea.App

let private client request =
    let start () =
        let executable =
            Environment.ProcessPath
            |> Option.ofObj
            |> Option.defaultWith (fun () -> invalidOp "Cannot locate the agent executable.")

        let info = ProcessStartInfo(executable)

        if String.Equals(Path.GetFileNameWithoutExtension executable, "dotnet", StringComparison.OrdinalIgnoreCase) then
            info.ArgumentList.Add(typeof<HostConfiguration>.Assembly.Location)

        info.ArgumentList.Add "open"
        info

    task {
        let directory = AgentDirectory.defaultPath ()
        let! connection = Connection.Connect(Path.Combine(directory, "clients.socket"), start, CancellationToken.None)
        let mutable failure = None

        try
            match request with
            | Some json ->
                let! result = TerminalClient.request connection (1024 * 1024) json CancellationToken.None

                match result with
                | Ok response -> printfn "%s" response
                | Error detail -> failure <- Some detail
            | None ->
                do!
                    TerminalClient.run
                        (Directory.GetCurrentDirectory())
                        ("session-" + Guid.NewGuid().ToString("N"))
                        connection
                        CancellationToken.None
        with error ->
            failure <- Some error.Message

        try
            do! connection.Close()
        with error ->
            failure <- Some error.Message

        return
            match failure with
            | None -> Ok()
            | Some detail -> Error detail
    }

let private run arguments =
    let complete result =
        match result with
        | Ok() -> 0
        | Error detail ->
            eprintfn "galatea: %s" detail
            2

    match arguments with
    | [| "backup"; destination |] -> Maintenance.backup (AgentDirectory.defaultPath ()) destination |> complete
    | [| "restore"; source |] -> Maintenance.restore (AgentDirectory.defaultPath ()) source |> complete
    | [||] when Console.IsInputRedirected || Console.IsOutputRedirected ->
        complete (Error "The terminal client needs an interactive terminal. Use open for JSONL or --request <json>.")
    | [||] -> client None |> fun work -> work.GetAwaiter().GetResult() |> complete
    | [| "--request"; json |] -> client (Some json) |> fun work -> work.GetAwaiter().GetResult() |> complete
    | [| "open" |]
    | [| "serve" |] ->
        use input = Console.OpenStandardInput()

        use output =
            new StreamWriter(Console.OpenStandardOutput(), Text.UTF8Encoding(false), 4096, true)

        use shutdown = new CancellationTokenSource()

        let cancel =
            ConsoleCancelEventHandler(fun _ event ->
                event.Cancel <- true
                shutdown.Cancel())

        Console.CancelKeyPress.AddHandler cancel

        try
            match
                (if arguments = [| "serve" |] then
                     AgentHost.serve (AgentDirectory.defaultPath ()) (Directory.GetCurrentDirectory()) shutdown.Token
                 else
                     AgentHost.run
                         (AgentDirectory.defaultPath ())
                         (Directory.GetCurrentDirectory())
                         input
                         output
                         shutdown.Token)
                    .GetAwaiter()
                    .GetResult()
            with
            | Ok() -> 0
            | Error detail ->
                eprintfn "galatea: %s" detail
                2
        finally
            Console.CancelKeyPress.RemoveHandler cancel
    | _ ->
        eprintfn "Usage: galatea [open | serve | --request <json> | backup <destination> | restore <source>]"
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
