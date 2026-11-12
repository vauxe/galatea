module Galatea.Build.SourceConventionTests

open System
open System.IO
open Expecto

let private repo = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../.."))

/// Files that may catch `InvalidOperationException`. Each entry guards a .NET call that throws it for a
/// state the caller cannot test first. Code must not throw it for an expected failure and catch it again.
let private allowed =
    [ "src/Galatea.App/Json.fs", "JsonProperty.Name throws it for a member name with a lone surrogate escape"
      "src/Galatea.App/DockerSandbox.fs", "Process.Start and Process.HasExited throw it for an unusable process"
      "src/Galatea.App/ShellCommands.fs",
      "Process.Kill and Process.HasExited throw it for a process that is not running"
      "src/Galatea.App/OwnedProcess.fs", "Process.Id throws it for a process that never started"
      "src/Galatea.App/Protocol/ClientContracts.fs", "JsonElement.GetString throws it for a lone surrogate escape"
      "src/Galatea.App/Tui/ToolPresentation.fs", "JsonElement accessors throw it for a value of another kind"
      "src/Galatea.Runtime/StrictJson.fs", "JsonElement accessors throw it for a value of another kind" ]

let private pattern = ":? InvalidOperationException"

let private sources () =
    Directory.EnumerateFiles(Path.Combine(repo, "src"), "*.fs", SearchOption.AllDirectories)
    |> Seq.filter (fun path ->
        let relative = Path.GetRelativePath(repo, path).Replace('\\', '/')
        not (relative.Contains "/obj/" || relative.Contains "/bin/"))

let tests =
    testList
        "unit.source conventions"
        [ testCase "InvalidOperationException is caught only where a BCL call throws it"
          <| fun _ ->
              let permitted = allowed |> List.map fst |> Set.ofList

              let offenders =
                  sources ()
                  |> Seq.map (fun path -> Path.GetRelativePath(repo, path).Replace('\\', '/'), File.ReadAllText path)
                  |> Seq.filter (fun (relative, text) -> text.Contains pattern && not (permitted.Contains relative))
                  |> Seq.map fst
                  |> List.ofSeq

              Expect.isEmpty
                  offenders
                  "Return Result for expected failures instead of throwing and catching InvalidOperationException. Extend the allow-list only for a BCL call."
          testCase "every allow-listed file still needs its entry"
          <| fun _ ->
              let stale =
                  allowed
                  |> List.map fst
                  |> List.filter (fun relative ->
                      not ((File.ReadAllText(Path.Combine(repo, relative))).Contains pattern))

              Expect.isEmpty stale "Remove allow-list entries for files that no longer catch InvalidOperationException." ]
