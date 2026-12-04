module Galatea.App.ReflectionGateTests

open System
open System.IO
open System.Reflection.Metadata
open System.Reflection.PortableExecutable
open System.Text.RegularExpressions
open Expecto

let tests =
    testList
        "production assembly references/unit"
        [
            testCase "source and build scripts use static contracts"
            <| fun () ->
                let forbidden =
                    Regex(
                        @"FSharp\.SystemTextJson|Microsoft\.FSharp\.Reflection|FSharpType|FSharpValue|JsonSerializer\.(Serialize|Deserialize)|MakeGenericMethod|MakeGenericType|Activator\.CreateInstance"
                    )

                let rec files directory =
                    seq {
                        yield! Directory.EnumerateFiles directory

                        for child in Directory.EnumerateDirectories directory do
                            if not (Set.contains (Path.GetFileName child) (set [ "bin"; "obj" ])) then
                                yield! files child
                    }

                let violations =
                    [
                        for tree in [ "src"; "tools" ] do
                            for path in files (Path.Combine(__SOURCE_DIRECTORY__, "../..", tree)) do
                                if
                                    Set.contains
                                        (Path.GetExtension path)
                                        (set [ ".fs"; ".fsx"; ".fsproj"; ".json"; ".props"; ".targets" ])
                                then
                                    for index, line in File.ReadLines path |> Seq.indexed do
                                        if forbidden.IsMatch line then
                                            yield $"{path}:{index + 1}"
                    ]

                Expect.isEmpty violations "forbidden source references"

            for project in [ "Agent"; "Protocol"; "Client"; "Runtime"; "App" ] do
                testCase project
                <| fun () ->
                    let path = Path.Combine(AppContext.BaseDirectory, $"Galatea.{project}.dll")
                    use file = File.OpenRead path
                    use image = new PEReader(file)
                    let metadata = image.GetMetadataReader()

                    let forbidden =
                        [
                            for h in metadata.AssemblyReferences do
                                let name = metadata.GetString(metadata.GetAssemblyReference(h).Name)

                                if name = "FSharp.SystemTextJson" then
                                    yield name
                            for h in metadata.TypeReferences do
                                let t = metadata.GetTypeReference h

                                if metadata.GetString(t.Namespace) = "Microsoft.FSharp.Reflection" then
                                    yield metadata.GetString t.Name
                            for h in metadata.MemberReferences do
                                let m = metadata.GetMemberReference h
                                let name = metadata.GetString m.Name

                                if name.Contains("PrintFormatToString", StringComparison.Ordinal) then
                                    yield name

                                if m.Parent.Kind = HandleKind.TypeReference then
                                    let owner = metadata.GetTypeReference(TypeReferenceHandle.op_Explicit m.Parent)

                                    if
                                        metadata.GetString(owner.Namespace) = "System.Text.Json"
                                        && metadata.GetString(owner.Name) = "JsonSerializer"
                                        && (name.StartsWith("Serialize", StringComparison.Ordinal)
                                            || name.StartsWith("Deserialize", StringComparison.Ordinal))
                                    then
                                        yield "JsonSerializer." + name
                        ]

                    Expect.isEmpty forbidden path
        ]
