module Galatea.App.Program

open System
open System.IO
open System.Threading

let private log message =
    Console.Error.WriteLine("galatea: " + message)

let private run options =
    use input = Console.OpenStandardInput()

    App.run
        (Wiring.services ())
        (Directory.GetCurrentDirectory())
        options
        input
        Console.Out
        Console.Error
        CancellationToken.None
    |> fun work -> work.GetAwaiter().GetResult()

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
                    log (sprintf "run failed — %A" error.reason)
                    2
            with failure ->
                log ("run failed — " + failure.Message)
                2
