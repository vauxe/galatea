module Galatea.App.Program

open System
open System.IO
open System.Threading

let private log message =
    Console.Error.WriteLine("galatea: " + message)

let private run options =
    use input = Console.OpenStandardInput()
    use shutdown = new CancellationTokenSource()

    let cancel =
        ConsoleCancelEventHandler(fun _ event ->
            event.Cancel <- true
            shutdown.Cancel())

    Console.CancelKeyPress.AddHandler cancel

    try
        AgentHost.run
            (AgentHost.services ())
            (Directory.GetCurrentDirectory())
            options
            input
            Console.Out
            Console.Error
            shutdown.Token
        |> fun work -> work.GetAwaiter().GetResult()
    finally
        Console.CancelKeyPress.RemoveHandler cancel

[<EntryPoint>]
let main arguments =
    match ShellWorker.tryRun arguments with
    | Some exitCode -> exitCode
    | None ->
        match Cli.parse arguments with
        | Error error ->
            log (sprintf "arguments rejected — %A" error.reason)
            1
        | Ok options ->
            try
                match run options with
                | Ok _ -> 0
                | Error error ->
                    log ("run failed — " + error)
                    2
            with failure ->
                log ("run failed — " + failure.Message)
                2
