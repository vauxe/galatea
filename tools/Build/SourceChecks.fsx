#r "FSharp.Compiler.Service.dll"
#load "SourceChecks.fs"

open System
open System.IO
open Galatea.Build.SourceChecks

let repo = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../.."))

let checks =
    Directory.EnumerateFiles(Path.Combine(repo, "src"), "*.fs", SearchOption.AllDirectories)
    |> Seq.sort
    |> Seq.choose (fun path ->
        let relative = Path.GetRelativePath(repo, path).Replace('\\', '/')

        if
            relative.Contains("/obj/", StringComparison.Ordinal)
            || relative.Contains("/bin/", StringComparison.Ordinal)
        then
            None
        else
            Some(checkSource relative (File.ReadAllText path)))
    |> Seq.toArray

let failures = checks |> Array.collect _.Failures

if failures.Length > 0 then
    for failure in failures do
        eprintfn "%s" failure

    exit 1

printfn
    "Checked %d files: %d catch-all handlers (%d boundary, %d rethrow); module boundaries clean."
    checks.Length
    (checks |> Array.sumBy _.CatchAlls)
    (checks |> Array.sumBy _.DocumentedBoundaries)
    (checks |> Array.sumBy _.RethrowingCatchAlls)
