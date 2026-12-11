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

        for name, dependencies in
            [
                "Agent", []
                "Protocol", []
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
