module Galatea.Build.TestMain

open System
open System.IO
open System.Xml.Linq
open Expecto
open Galatea
open Galatea.TestSupport

let private projectDependencies =
    testCase "production project dependencies match ARCHITECTURE.md" (fun () ->
        let source = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../../src"))

        let project name =
            Path.Combine(source, $"Galatea.{name}", $"Galatea.{name}.fsproj")

        let core = XDocument.Load(project "Core")

        Expect.equal
            (core.Descendants(XName.Get "IsAotCompatible") |> Seq.map _.Value |> Seq.toList)
            [ "true" ]
            "Core must be AOT compatible"

        Expect.isEmpty (core.Descendants(XName.Get "PackageReference")) "Core must stay package-free"

        for path in Directory.EnumerateFiles(source, "*.fsproj", SearchOption.AllDirectories) do
            if path <> project "Core" then
                for item in XDocument.Load(path).Descendants(XName.Get "Compile") do
                    match item.Attribute(XName.Get "Include") |> Option.ofObj with
                    | Some includePath ->
                        Expect.notEqual
                            (Path.GetFileName(includePath.Value.Replace('\\', '/')))
                            "CoreValues.fs"
                            $"Use a project reference to Core in {path}"
                    | None -> ()

        for name, dependencies in
            [
                "Core", []
                "Agent", [ "Core" ]
                "Protocol", [ "Core" ]
                "Client", [ "Protocol" ]
                "Runtime", [ "Agent"; "Protocol" ]
                "App", [ "Agent"; "Protocol"; "Client"; "Runtime" ]
            ] do
            let path = project name
            let expected = List.map project dependencies |> List.sort

            let actual =
                XDocument.Load(path).Descendants(XName.Get "ProjectReference")
                |> Seq.map (fun reference ->
                    let includePath = reference.Attribute(XName.Get "Include") |> nonNull
                    Path.GetFullPath(includePath.Value.Replace('\\', '/'), Path.GetDirectoryName(path) |> nonNull))
                |> Seq.sort
                |> Seq.toList

            Expect.equal actual expected path)

[<EntryPoint>]
let main argv =
    match TestInfrastructureTests.tryRun argv with
    | Some code -> code
    | None ->
        runTests
            argv
            (testList
                "Galatea.Build"
                [
                    AotTests.tests
                    AvatarGlyphsTests.tests
                    ProtocolCodecsTests.tests
                    TestInfrastructureTests.tests
                    DocChecksTests.tests
                    LocalInstallTests.tests
                    testList
                        "assembly references/unit"
                        [
                            projectDependencies
                            testCase "Build" (fun () ->
                                let path = Path.Combine(AppContext.BaseDirectory, "Build.dll")
                                Expect.isEmpty (StringComparisonGate.violationsInFile path) path
                                Expect.isEmpty (MonitorLockGate.violationsInFile path) path
                                Expect.isEmpty (NativeImportGate.violationsInFile path) path)
                        ]
                ])
