module Galatea.App.Program

open System
open System.IO
open System.Threading
open Galatea.App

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
    | [||]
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
        eprintfn "Usage: galatea [open | serve | backup <destination> | restore <source>]"
        1

[<EntryPoint>]
let main arguments =
    match ShellWorkerProcess.tryRun arguments with
    | Some result -> result
    | None -> run arguments
