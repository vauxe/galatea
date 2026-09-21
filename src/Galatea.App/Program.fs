module Galatea.App.Program

open System
open System.IO
open System.Threading
open Galatea.App

let private run arguments =
    if arguments <> [||] && arguments <> [| "open" |] then
        eprintfn "This build supports open mode only; other clients have not been ported yet."
        1
    else
        use input = Console.OpenStandardInput()
        use shutdown = new CancellationTokenSource()

        let cancel =
            ConsoleCancelEventHandler(fun _ event ->
                event.Cancel <- true
                shutdown.Cancel())

        Console.CancelKeyPress.AddHandler cancel

        try
            match
                (AgentHost.run
                    (AgentDirectory.defaultPath ())
                    (Directory.GetCurrentDirectory())
                    input
                    Console.Out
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

[<EntryPoint>]
let main arguments =
    match ShellWorkerProcess.tryRun arguments with
    | Some result -> result
    | None -> run arguments
