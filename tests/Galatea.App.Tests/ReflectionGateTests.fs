module Galatea.App.ReflectionGateTests

open System
open System.IO
open System.Reflection
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open System.Reflection.PortableExecutable
open System.Text.RegularExpressions
open Expecto
open Galatea

let private implicitStringComparison (text: string) (value: string) =
    text.StartsWith(value), text.EndsWith(value)

let private cultureStringComparison (text: string) (value: string) =
    text.StartsWith(value, false, null), text.EndsWith(value, false, null)

let private explicitStringComparison (text: string) (value: string) =
    text.StartsWith(value, StringComparison.Ordinal), text.EndsWith(value, StringComparison.Ordinal)

let private charComparison (text: string) (value: char) =
    text.StartsWith(value), text.EndsWith(value)

let private spanComparison (text: string) (value: string) =
    text.AsSpan().StartsWith(value.AsSpan()), text.AsSpan().EndsWith(value.AsSpan())

let tests =
    testList
        "production assembly references/unit"
        [
            testCase "string prefix and suffix checks allow only char and explicit comparison overloads"
            <| fun () ->
                Expect.equal (implicitStringComparison "aba" "a") (true, true) "implicit string overloads"
                Expect.equal (cultureStringComparison "aba" "a") (true, true) "culture-sensitive string overloads"
                Expect.equal (explicitStringComparison "aba" "a") (true, true) "explicit string overloads"
                Expect.equal (charComparison "aba" 'a') (true, true) "char overloads"
                Expect.equal (spanComparison "aba" "a") (true, true) "span overloads"

                let path = Path.Combine(AppContext.BaseDirectory, "Galatea.App.Tests.dll")
                use file = File.OpenRead path
                use image = new PEReader(file)
                let metadata = image.GetMetadataReader()

                Expect.equal
                    (StringComparisonGate.violations metadata |> List.sort)
                    [
                        "System.String.EndsWith(string)"
                        "System.String.EndsWith(string, bool, System.Globalization.CultureInfo)"
                        "System.String.StartsWith(string)"
                        "System.String.StartsWith(string, bool, System.Globalization.CultureInfo)"
                    ]
                    "only the four forbidden signatures are reported"

                let testModule = Assembly.GetExecutingAssembly().ManifestModule

                let resolve (handle: EntityHandle) =
                    let method = testModule.ResolveMethod(MetadataTokens.GetToken handle) |> nonNull

                    method.Name,
                    [
                        for parameter in method.GetParameters() -> parameter.ParameterType.ToString()
                    ]

                let references =
                    [
                        for handle in metadata.MemberReferences do
                            let reference = metadata.GetMemberReference handle
                            let name = metadata.GetString reference.Name

                            if
                                (name = "StartsWith" || name = "EndsWith")
                                && reference.Parent.Kind = HandleKind.TypeReference
                            then
                                let owner =
                                    metadata.GetTypeReference(TypeReferenceHandle.op_Explicit reference.Parent)

                                if metadata.GetString owner.Namespace = "System" then
                                    let memberHandle: EntityHandle = MemberReferenceHandle.op_Implicit handle
                                    yield memberHandle, metadata.GetString owner.Name
                    ]

                let strings =
                    references
                    |> List.choose (fun (handle, owner) -> if owner = "String" then Some(resolve handle) else None)

                // Span extension calls instantiate generic MemberReferences through MethodSpecifications.
                let spans =
                    [
                        for row in 1 .. metadata.GetTableRowCount TableIndex.MethodSpec do
                            let handle = MetadataTokens.MethodSpecificationHandle row
                            let spec = metadata.GetMethodSpecification handle

                            if List.contains (spec.Method, "MemoryExtensions") references then
                                let mutable signature = metadata.GetBlobReader spec.Signature
                                signature.ReadSignatureHeader() |> ignore

                                if
                                    signature.ReadCompressedInteger() = 1
                                    && signature.ReadSignatureTypeCode() = SignatureTypeCode.Char
                                then
                                    yield resolve (MethodSpecificationHandle.op_Implicit handle)
                    ]

                for name in [ "StartsWith"; "EndsWith" ] do
                    Expect.contains strings (name, [ "System.Char" ]) $"String.{name}(char) MemberReference"

                    Expect.contains
                        strings
                        (name, [ "System.String"; "System.StringComparison" ])
                        $"String.{name}(string, StringComparison) MemberReference"

                    Expect.contains
                        spans
                        (name, [ "System.ReadOnlySpan`1[System.Char]"; "System.ReadOnlySpan`1[System.Char]" ])
                        $"MemoryExtensions.{name}<char> MemberReference"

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
                            yield! StringComparisonGate.violations metadata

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
