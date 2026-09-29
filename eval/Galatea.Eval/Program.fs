module Galatea.Eval.Program

open System
open System.IO

[<EntryPoint>]
let main arguments =
    try
        match arguments with
        | [| "scripted"; repo; taskDirectory |] -> Scripted.run repo taskDirectory
        | arguments when arguments.Length > 0 && arguments[0] = "simulator" ->
            let repo =
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"))

            ManualSimulator.run repo arguments[1..]
        | arguments when arguments.Length > 0 && arguments[0] = "live" ->
            let repo =
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"))

            LiveScenarios.run repo arguments[1..]
        | _ ->
            eprintfn
                "Usage: Galatea.Eval scripted <repo> <task-directory> | simulator [--output <root-directory>] [--verify] | live --output <directory> [--model <model>]"

            2
    with error ->
        eprintfn "Evaluation failed: %s" error.Message
        2
