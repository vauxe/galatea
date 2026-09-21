#load "Runner.fsx"

open System
open System.IO

let arguments = fsi.CommandLineArgs |> Array.skip 1 |> Array.toList

let rec parse values live =
    function
    | [] -> values, live
    | "--live" :: rest -> parse values true rest
    | name :: value :: rest when List.contains name [ "--suite"; "--executor"; "--output"; "--trials" ] ->
        if Map.containsKey name values then
            invalidArg name "Duplicate option."

        parse (Map.add name value values) live rest
    | _ ->
        invalidArg
            "arguments"
            "Use --executor <json> --output <new-directory> [--suite <directory>] [--trials <count>] [--live]."

try
    let values, live = parse Map.empty false arguments
    let repo = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, ".."))

    let required name =
        Map.tryFind name values
        |> Option.defaultWith (fun () -> invalidArg name "Option required.")

    let suite =
        Map.tryFind "--suite" values
        |> Option.defaultValue (Path.Combine(repo, "eval", "tasks"))

    let trials =
        Map.tryFind "--trials" values |> Option.map Int32.Parse |> Option.defaultValue 5

    let results =
        Runner.runSuite
            repo
            (Path.GetFullPath suite)
            (required "--executor" |> Path.GetFullPath)
            (required "--output" |> Path.GetFullPath)
            trials
            live

    if results |> Array.exists (fun result -> result.status <> "passed") then
        exit 1
with failure ->
    eprintfn "Evaluation failed: %s" failure.Message
    exit 2
