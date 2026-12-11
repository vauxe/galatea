module Program

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Xml.Linq

let private repo = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", ".."))
let private solution = "galatea.slnx"

let private dotnet arguments =
    TestProcess.runCommand repo "dotnet" arguments

let private projects (prefix: string) =
    let paths =
        XDocument.Load(Path.Combine(repo, solution)).Descendants(XName.Get "Project")
        |> Seq.map (fun project -> (project.Attribute(XName.Get "Path") |> nonNull).Value.Replace('\\', '/'))
        |> Seq.filter (fun path -> path.StartsWith(prefix, StringComparison.Ordinal))
        |> Seq.toList

    if List.isEmpty paths then
        invalidOp $"No {prefix} projects in {solution}."

    paths

let private testProjects = lazy (TestSuites.discover repo (projects "tests/"))

let private tests kinds =
    TestSuites.run repo testProjects.Value kinds

let private restore freshAudit =
    dotnet
        [
            "restore"
            solution
            "--locked-mode"
            if freshAudit then
                "--force"
                "--no-http-cache"
                "-p:NuGetAudit=true"
                "-p:NuGetAuditMode=all"
                "-p:NuGetAuditLevel=low"
        ]

[<NoEquality; NoComparison>]
type private TargetSpec =
    {
        Name: string
        Description: string
        Dependencies: string list
        Action: unit -> unit
    }

let private fullKinds = [ "integration"; "e2e" ]

let private targets =
    [
        {
            Name = "restore"
            Description = "Locked NuGet restore for the solution"
            Dependencies = []
            Action = fun () -> restore false
        }
        {
            Name = "tools"
            Description = "Restore Fantomas"
            Dependencies = []
            Action = fun () -> dotnet [ "tool"; "restore" ]
        }
        {
            Name = "doc-check"
            Description = "Verify local Markdown links and heading anchors"
            Dependencies = []
            Action = fun () -> Galatea.Build.DocChecks.checkRepository repo
        }
        {
            Name = "format"
            Description = "Format src, tests, and tools with Fantomas"
            Dependencies = [ "tools" ]
            Action = fun () -> dotnet [ "fantomas"; "src"; "tests"; "tools" ]
        }
        {
            Name = "format-check"
            Description = "Check Fantomas formatting for src, tests, and tools"
            Dependencies = [ "tools" ]
            Action = fun () -> dotnet [ "fantomas"; "check"; "src"; "tests"; "tools" ]
        }
        {
            Name = "audit"
            Description = "Check solution and build project packages for vulnerabilities"
            Dependencies = [ "restore" ]
            Action = ignore
        }
        {
            Name = "lint"
            Description = "Run doc-check, format-check, and audit"
            Dependencies = [ "doc-check"; "format-check"; "audit" ]
            Action = ignore
        }
        {
            Name = "build"
            Description = "Build the solution without restoring"
            Dependencies = [ "restore" ]
            Action = fun () -> dotnet [ "build"; solution; "--no-restore"; "-v"; "quiet"; "-graphBuild" ]
        }
        {
            Name = "install"
            Description = "Publish Release and install galatea under ~/.local"
            Dependencies = [ "restore" ]
            Action = fun () -> Galatea.Build.LocalInstall.run repo
        }
        {
            Name = "avatar-glyphs"
            Description = "Reproduce the bundled avatar glyph atlas"
            Dependencies = []
            Action = fun () -> AvatarGlyphs.export repo
        }
        {
            Name = "protocol-codecs"
            Description = "Regenerate the client wire codecs and check their formatting"
            Dependencies = [ "tools" ]
            Action =
                fun () ->
                    let path = "src/Galatea.Protocol/Protocol/ProtocolCodecs.fs"
                    File.WriteAllText(Path.Combine(repo, path), Galatea.Build.ProtocolCodecsGen.render ())
                    dotnet [ "fantomas"; "check"; path ]
        }
        {
            Name = "sqlite-native"
            Description = "Build the host static SQLite library"
            Dependencies = []
            Action = fun () -> SqliteNative.build repo
        }
        {
            Name = "avatar-native"
            Description = "Build the native wgpu avatar renderer"
            Dependencies = []
            Action = fun () -> AvatarNative.build repo
        }
        {
            Name = "avatar-abi"
            Description = "Run the native asset-table ABI case and require execution"
            Dependencies = [ "avatar-native"; "build" ]
            Action = fun () -> TestSuites.avatarAbi repo
        }
        {
            Name = "publish-aot"
            Description = "Publish and inspect the host RID single executable"
            Dependencies = [ "avatar-native"; "sqlite-native" ]
            Action = fun () -> Aot.publish repo
        }
        {
            Name = "aot-smoke"
            Description = "Exercise the existing Linux NativeAOT executable in a clean directory"
            Dependencies = []
            Action = fun () -> (Aot.smoke repo).GetAwaiter().GetResult()
        }
        {
            Name = "unit"
            Description = "Build and run unit test suites"
            Dependencies = [ "build" ]
            Action = fun () -> tests [ "unit" ]
        }
        {
            Name = "terminal-device"
            Description = "Build and run terminal device integration tests"
            Dependencies = [ "build" ]
            Action = fun () -> TestSuites.terminalDevice repo
        }
        {
            Name = "terminal-lifecycle"
            Description = "Run terminal lifecycle integration tests with one thread-pool worker"
            Dependencies = [ "build" ]
            Action = fun () -> TestSuites.terminalLifecycle repo
        }
        {
            Name = "full"
            Description = "Build and run integration and end-to-end test suites"
            Dependencies = [ "build" ]
            Action = fun () -> tests fullKinds
        }
        {
            Name = "quick"
            Description = "Run local documentation, formatting, and unit checks"
            Dependencies = [ "doc-check"; "format-check"; "unit" ]
            Action = ignore
        }
        {
            Name = "check"
            Description = "Run lint, unit, and full checks"
            Dependencies = [ "lint"; "build" ]
            Action = fun () -> tests ("unit" :: fullKinds)
        }
    ]

let private targetsByName =
    targets |> List.map (fun target -> target.Name, target) |> dict

let private printList () =
    for target in targets do
        let deps =
            if target.Dependencies.IsEmpty then
                ""
            else
                let names = String.concat ", " target.Dependencies
                $" (deps: {names})"

        printfn "%-14s %s%s" target.Name target.Description deps

let private execute names =
    let scheduled = HashSet<string>(StringComparer.Ordinal)
    let active = HashSet<string>(StringComparer.Ordinal)
    let plan = ResizeArray<TargetSpec>()
    let timings = ResizeArray<string * TimeSpan>()
    let total = Stopwatch.StartNew()

    let rec schedule targetName =
        if not (scheduled.Contains targetName) then
            let target =
                match targetsByName.TryGetValue targetName with
                | true, spec -> spec
                | false, _ -> failwithf "Unknown target '%s'. Run with --list to see available targets." targetName

            if not (active.Add targetName) then
                failwithf "Cyclic target dependency involving '%s'." targetName

            for dependency in target.Dependencies do
                schedule dependency

            active.Remove targetName |> ignore
            scheduled.Add targetName |> ignore
            plan.Add target

    List.iter schedule names

    for target in plan do
        printfn "==> %s" target.Name
        let timer = Stopwatch.StartNew()

        if target.Name = "restore" && scheduled.Contains "audit" then
            restore true
        else
            target.Action()

        timer.Stop()
        timings.Add(target.Name, timer.Elapsed)

    total.Stop()
    printfn ""
    printfn "Target summary:"

    for targetName, elapsed in timings do
        printfn "  %-14s %.2fs" targetName elapsed.TotalSeconds

    printfn "  %-14s %.2fs" "total" total.Elapsed.TotalSeconds

[<EntryPoint>]
let main argv =
    try
        match Array.toList argv with
        | [] ->
            execute [ "check" ]
            0
        | [ "--list" ]
        | [ "-l" ] ->
            printList ()
            0
        | [ "--help" ]
        | [ "-h" ] ->
            printfn "Usage: dotnet run --project tools/Build -- [--target <name>... | --list]"
            printList ()
            0
        | "--target" :: (_ :: _ as names)
        | "-t" :: (_ :: _ as names) ->
            execute names
            0
        | [ name ] when not (name.StartsWith("-", StringComparison.Ordinal)) ->
            execute [ name ]
            0
        | _ ->
            eprintfn "Usage: dotnet run --project tools/Build -- [--target <name>... | --list]"
            1
    with error ->
        // boundary: Report the failed build target and return a nonzero process exit code.
        eprintfn "Build failed: %s" error.Message
        1
