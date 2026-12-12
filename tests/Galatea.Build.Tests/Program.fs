module Galatea.Build.TestMain

open System
open System.IO
open System.Reflection
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open System.Reflection.PortableExecutable
open System.Xml.Linq
open Expecto
open Galatea
open Galatea.TestSupport

let private projectDependencies =
    testCase "production project dependencies match ARCHITECTURE.md" (fun () ->
        let source = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../../src"))

        let project name =
            Path.Combine(source, $"Galatea.{name}", $"Galatea.{name}.fsproj")

        let graph =
            [
                "Core", []
                "Agent", [ "Core" ]
                "Protocol", [ "Core" ]
                "Common", [ "Core"; "Protocol" ]
                "Client", [ "Protocol"; "Common" ]
                "Runtime", [ "Agent"; "Protocol"; "Common" ]
                "App", [ "Protocol"; "Common"; "Client"; "Runtime" ]
            ]

        let projects directory =
            Directory.EnumerateFiles(directory, "*.fsproj", SearchOption.AllDirectories)

        let includes path element =
            XDocument.Load(path: string).Descendants(XName.Get element)
            |> Seq.choose (fun item -> item.Attribute(XName.Get "Include") |> Option.ofObj)
            |> Seq.map (fun item ->
                Path.GetFullPath(item.Value.Replace('\\', '/'), Path.GetDirectoryName(path) |> nonNull))

        Expect.equal
            (projects source |> Seq.sort |> Seq.toList)
            (graph |> List.map (fst >> project) |> List.sort)
            "production project set"

        for name, dependencies in graph do
            let path = project name
            let expected = List.map project dependencies |> List.sort
            let actual = includes path "ProjectReference" |> Seq.sort |> Seq.toList
            Expect.equal actual expected path

        let core = XDocument.Load(project "Core")

        Expect.equal
            (core.Descendants(XName.Get "IsAotCompatible") |> Seq.map _.Value |> Seq.toList)
            [ "true" ]
            "Core must be AOT compatible"

        Expect.isEmpty (core.Descendants(XName.Get "PackageReference")) "Core must stay package-free"

        let coreDirectory =
            Path.Combine(source, "Galatea.Core") + string Path.DirectorySeparatorChar

        for directory in [ "src"; "tests"; "tools" ] do
            for path in projects (Path.Combine(source, "..", directory) |> Path.GetFullPath) do
                if path <> project "Core" then
                    for file in includes path "Compile" do
                        Expect.isFalse
                            (file.StartsWith(coreDirectory, StringComparison.Ordinal))
                            $"Use a project reference to Core in {path} instead of linking {file}")

let private forbiddenProtocolType (ns: string) (name: string) =
    (ns = "System.IO"
     && (name = "File"
         || name = "Directory"
         || name = "FileStream"
         || name = "FileInfo"
         || name = "DirectoryInfo"))
    || (ns = "System.Diagnostics" && (name = "Process" || name = "ProcessStartInfo"))
    || ns.StartsWith("System.Net.Sockets", StringComparison.Ordinal)

let private pureProtocol =
    testCase "Protocol declares no native imports or managed OS I/O" (fun () ->
        let path = typeof<Galatea.Protocol.SessionSetup>.Assembly.Location
        use file = File.OpenRead path
        use image = new PEReader(file)
        let metadata = image.GetMetadataReader()
        Expect.equal (metadata.GetTableRowCount TableIndex.ImplMap) 0 path

        for handle in metadata.MethodDefinitions do
            let method = metadata.GetMethodDefinition handle

            if method.Attributes &&& MethodAttributes.PinvokeImpl <> enum 0 then
                failtestf "Native import in Protocol: %s" (metadata.GetString method.Name)

        for handle in metadata.TypeReferences do
            let reference = metadata.GetTypeReference handle
            let ns = metadata.GetString reference.Namespace
            let name = metadata.GetString reference.Name

            if forbiddenProtocolType ns name then
                failtestf "Forbidden OS/IO type reference in Protocol: %s.%s" ns name

        Expect.isTrue (forbiddenProtocolType "System.IO" "File") "detects System.IO.File"
        Expect.isTrue (forbiddenProtocolType "System.Diagnostics" "Process") "detects Process"
        Expect.isFalse (forbiddenProtocolType "System.IO" "Path") "allows Path validation"
        Expect.isFalse (forbiddenProtocolType "System.IO" "Stream") "allows abstract Stream")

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
                            pureProtocol
                            testCase "Build" (fun () ->
                                let path = Path.Combine(AppContext.BaseDirectory, "Build.dll")
                                Expect.isEmpty (StringComparisonGate.violationsInFile path) path
                                Expect.isEmpty (MonitorLockGate.violationsInFile path) path
                                Expect.isEmpty (NativeImportGate.violationsInFile path) path)
                        ]
                ])
