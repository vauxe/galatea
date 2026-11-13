module Galatea.Build.SourceConventionTests

open System
open System.IO
open Expecto

let private repo = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../.."))

let private pattern = ":? InvalidOperationException"

let private sources () =
    Directory.EnumerateFiles(Path.Combine(repo, "src"), "*.fs", SearchOption.AllDirectories)
    |> Seq.filter (fun path ->
        let relative = Path.GetRelativePath(repo, path).Replace('\\', '/')
        not (relative.Contains "/obj/" || relative.Contains "/bin/"))

let tests =
    testList
        "unit.source conventions"
        [ testCase "source code never catches InvalidOperationException"
          <| fun _ ->
              let offenders =
                  sources ()
                  |> Seq.filter (fun path -> (File.ReadAllText path).Contains pattern)
                  |> Seq.map (fun path -> Path.GetRelativePath(repo, path).Replace('\\', '/'))
                  |> List.ofSeq

              Expect.isEmpty
                  offenders
                  "Return Result for expected failures. Read JSON text through StrictJson, and track process state instead of catching BCL state errors."
          testCase "SQL names stored JSON members through StorePath"
          <| fun _ ->
              let offenders =
                  sources ()
                  |> Seq.filter (fun path -> (File.ReadAllText path).Contains "'$.")
                  |> Seq.map (fun path -> Path.GetRelativePath(repo, path).Replace('\\', '/'))
                  |> List.ofSeq

              Expect.isEmpty offenders "Use a StorePath constant, which nameof ties to the stored record member." ]
