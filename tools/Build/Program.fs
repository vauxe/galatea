open System
open System.IO
open System.Xml.Linq
open Fake.Core
open Fake.Core.TargetOperators

let repo = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", ".."))
let solution = "galatea.slnx"

let dotnet arguments =
    CreateProcess.fromRawCommand "dotnet" arguments
    |> CreateProcess.withWorkingDirectory repo
    |> CreateProcess.ensureExitCode
    |> Proc.run
    |> ignore

let projects prefix =
    let paths =
        XDocument.Load(Path.Combine(repo, solution)).Descendants(XName.Get "Project")
        |> Seq.map (fun project -> (project.Attribute(XName.Get "Path") |> nonNull).Value.Replace('\\', '/'))
        |> Seq.filter (fun path -> path.StartsWith(prefix, StringComparison.Ordinal))
        |> Seq.toList

    if List.isEmpty paths then
        invalidOp $"No {prefix} projects in {solution}."

    paths

let testProjects = lazy (TestSuites.discover repo (projects "tests/"))

let tests kinds =
    TestSuites.run repo testProjects.Value kinds

let private run argv =
    Context.setExecutionContext (Context.Fake(Context.FakeExecutionContext.Create false "Build" (Array.toList argv)))

    Target.create "restore" (fun _ -> dotnet [ "restore"; solution; "--locked-mode" ])
    Target.create "tools" (fun _ -> dotnet [ "tool"; "restore" ])
    Target.create "format" (fun _ -> dotnet [ "fantomas"; "src"; "tests"; "tools" ])
    Target.create "format-check" (fun _ -> dotnet [ "fantomas"; "--check"; "src"; "tests"; "tools" ])

    Target.create "audit" (fun _ ->
        dotnet
            [ "list"
              solution
              "package"
              "--vulnerable"
              "--include-transitive"
              "--no-restore" ]

        dotnet
            [ "list"
              "tools/Build/Build.fsproj"
              "package"
              "--vulnerable"
              "--include-transitive"
              "--no-restore" ])

    Target.create "analyze" (fun _ -> dotnet [ "msbuild"; solution; "-t:AnalyzeFSharpProject"; "-v:quiet"; "-m:1" ])

    Target.create "source-check" (fun _ -> dotnet [ "fsi"; "tools/Build/SourceChecks.fsx" ])

    Target.create "lint" ignore

    Target.create "build" (fun _ -> dotnet [ "build"; solution; "--no-restore"; "-v"; "quiet"; "-graphBuild"; "-m:1" ])

    Target.create "avatar-glyphs" (fun _ -> AvatarGlyphs.export repo)
    Target.create "avatar-native" (fun _ -> AvatarNative.build repo)

    Target.create "unit" (fun _ -> tests [ "unit" ])
    Target.create "full" (fun _ -> tests [ "integration"; "e2e" ])

    Target.create "check" ignore

    "source-check" ==> "lint" |> ignore
    "tools" ==> "format" |> ignore
    "tools" ==> "format-check" ==> "lint" |> ignore
    "restore" ==> "audit" ==> "lint" |> ignore
    "tools" ==> "analyze" ==> "lint" |> ignore
    "restore" ==> "analyze" |> ignore
    "restore" ==> "build" ==> "unit" ==> "check" |> ignore
    "build" ==> "full" ==> "check" |> ignore
    "lint" ==> "check" |> ignore
    "lint" ?=> "build" |> ignore
    "unit" ?=> "full" |> ignore

    try
        Target.runOrDefault "check"
        0
    with :? BuildFailedException ->
        1

[<EntryPoint>]
let main argv =
    match TestProcess.tryRun argv with
    | Some code -> code
    | None -> run argv
