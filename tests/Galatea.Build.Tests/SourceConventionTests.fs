module Galatea.Build.SourceConventionTests

open System
open System.IO
open Expecto
open Galatea.Build.SourceChecks

let private repo = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../.."))

let private sources () =
    Directory.EnumerateFiles(Path.Combine(repo, "src"), "*.fs", SearchOption.AllDirectories)
    |> Seq.filter (fun path ->
        let relative = Path.GetRelativePath(repo, path).Replace('\\', '/')
        not (relative.Contains "/obj/" || relative.Contains "/bin/"))

let private appFixture layer = $"src/Galatea.App/{layer}/Fixture.fs"

let private checkFixture path ownNamespace body =
    checkSource path $"module Galatea.{ownNamespace}.Fixture\n{body}"

let private expectForbidden path ownNamespace namespaceName body =
    let result = checkFixture path ownNamespace body

    Expect.equal
        result.Failures
        [| $"{path}:2: forbidden cross-layer reference to {namespaceName}." |]
        "report the forbidden namespace once at its source line"

let private layerDependencies =
    [
        "src/Galatea.Agent/Fixture.fs", "Agent", []
        appFixture "Common", "App.Common", []
        appFixture "Media", "App.Media", [ "App.Common" ]
        appFixture "Protocol", "Protocol", [ "App.Common" ]
        appFixture "Terminal", "Terminal", [ "App.Common" ]
        appFixture "Avatar", "Avatar", [ "App.Common"; "Terminal" ]
        appFixture "Tui/Panels", "Tui", [ "App.Common"; "Protocol"; "Terminal"; "Avatar" ]
        appFixture "Providers", "App.Providers", [ "App.Common"; "App.Media"; "Agent" ]
        appFixture "Tools", "App.Tools", [ "App.Common"; "Agent" ]
        appFixture "Transport", "App.Transport", [ "App.Common"; "Protocol" ]
        appFixture "Backend",
        "App.Backend",
        [
            "App"
            "App.Common"
            "App.Media"
            "App.Providers"
            "App.Tools"
            "App.Transport"
            "Agent"
            "Protocol"
        ]
    ]

let tests =
    testList
        "unit.source conventions"
        [
            testCase "namespace rules cover declaration types and attribute arguments" (fun () ->
                for body in
                    [
                        "type T(x: Galatea.Agent.SessionId) = class end"
                        "type T((x: Galatea.Agent.SessionId), [<Attr>] y: int) = class end"
                        "let value = { new System.IDisposable with member _.Dispose() = ()\n              interface System.IComparable<Galatea.Agent.SessionId> with member _.CompareTo _ = 0 }"
                        "open type Galatea.Agent.Type"
                        "[<Galatea.Agent.Attr>]\ntype T() = class end"
                        "[<Attr(Galatea.Agent.Enum.Value)>]\nlet value = 1"
                        "[<Types([|typeof<Galatea.Agent.SessionId>|])>]\ntype T() = class end"
                        "[<Types([|typeof<int>; typeof<Galatea.Agent.SessionId>|])>]\ntype T() = class end"
                        "exception X of Galatea.Agent.Type"
                        "type T = Galatea.Agent.Type<int>"
                        "type T = { Value: Galatea.Agent.Type }"
                        "type T = A of Galatea.Agent.Type"
                        "type T() = inherit Galatea.Agent.Type()"
                        "type T() = interface Galatea.Agent.I with member _.M() = ()"
                        "type T = abstract M: Galatea.Agent.Type -> unit"
                        "type T = val X: Galatea.Agent.Type"
                        "type T<'A when 'A :> Galatea.Agent.Type> = { X:'A }"
                        "let value = foo<Galatea.Agent.Type> ()"
                        "let value = { new Galatea.Agent.Type() with member _.M() = () }"
                    ] do
                    let result = checkFixture (appFixture "Tui") "Tui" body
                    Expect.equal result.Failures.Length 1 "each explicit cross-layer reference is rejected"
                    Expect.stringContains result.Failures[0] "forbidden cross-layer reference to Galatea.Agent" body)
            testCase "typed traversal inspects asynchronous and finally catch-all boundaries" (fun () ->
                for body in
                    [
                        "let run () = task { do! (task { try () with _ -> () }) }"
                        "let run () = task { let! x = task { try return 1 with _ -> return 0 } in return x }"
                        "let run () = try (try () with _ -> ()) finally ()"
                    ] do
                    let result = checkFixture (appFixture "Tools") "App.Tools" body
                    Expect.equal result.CatchAlls 1 "nested handler is visited once"
                    Expect.equal result.Failures.Length 1 "undocumented swallowing is rejected"

                for body in
                    [
                        "let run () = task { try return 1 with _ -> let! x = task { return 0 } in return reraise () }"
                        "let run () = try () with _ -> try reraise () finally ()"
                        "let run () = task { try () with _ -> do! (raise (System.Exception())) }"
                    ] do
                    let result = checkFixture (appFixture "Tools") "App.Tools" body
                    Expect.equal result.CatchAlls 1 "handler is visited once"
                    Expect.equal result.RethrowingCatchAlls 1 "terminal rethrow survives computation expressions"
                    Expect.isEmpty result.Failures "rethrowing cleanup passes")
            testCase "string prefix and suffix calls require explicit comparison semantics"
            <| fun () ->
                let path = appFixture "Common"

                for methodName in [ "StartsWith"; "EndsWith" ] do
                    for template in
                        [
                            "s.METHOD(\"a\")"
                            "s.METHOD \"a\""
                            "s.METHOD(prefix)"
                            "s.METHOD prefix"
                            "s.METHOD(a + b)"
                            "s.METHOD $\"{a}\""
                            "s.METHOD($\"{a}\")"
                            "s.METHOD(getPrefix ())"
                            "s.METHOD(if flag then a else b)"
                            "s.METHOD(((prefix)))"
                            "(s.METHOD) ((prefix))"
                            "(s.METHOD : string -> bool) \"a\""
                            "((s.Trim().METHOD : string -> bool)) prefix"
                            "s.METHOD(prefix : string)"
                            "s.METHOD(prefix : Other.Char)"
                            "((s)).METHOD \"a\""
                            "s.Trim().METHOD \"a\""
                            "s.Trim().METHOD(\"a\")"
                            "items[0].METHOD prefix"
                            "(getText ()).METHOD prefix"
                            "s.AsSpan().ToString().METHOD prefix"
                            "(s.AsSpan().ToString() : string).METHOD \"x\""
                            "(s.AsSpan().ToString() : (string)).METHOD \"x\""
                            "(s : Other.Span<byte>).METHOD prefix"
                            "s.METHOD(c : (Other.Char))"
                            "s.METHOD(prefix.AsSpan().ToString())"
                            "s.METHOD(ReadOnlySpan<char>(chars).ToString())"
                            "s.METHOD(prefix.AsSpan<byte>().ToString())"
                            "Span(bytes).ToString().METHOD prefix"
                            "s.METHOD((new ReadOnlySpan(prefix)).ToString())"
                            "_.METHOD(\"a\")"
                            "_.METHOD \"a\""
                            "_.METHOD(prefix)"
                            "_.METHOD prefix"
                            "_.METHOD(((prefix)))"
                            "(_.METHOD) ((prefix))"
                            "_.Trim().METHOD(\"a\")"
                            "_.Text.METHOD prefix"
                            "values |> List.filter (_.METHOD(\"a\"))"
                            "values |> List.filter (fun s -> s.METHOD prefix)"
                            "async { return s.METHOD prefix }"
                            "<@ s.METHOD prefix @>"
                        ] do
                        let expression = template.Replace("METHOD", methodName)
                        let result = checkFixture path "App.Common" $"let value = {expression}"

                        Expect.equal
                            result.Failures
                            [|
                                $"{path}:2: {methodName} with one string argument must specify StringComparison or explicit ignoreCase and culture arguments."
                            |]
                            expression
            testCase "explicit comparisons char arguments and spans pass"
            <| fun () ->
                for methodName in [ "StartsWith"; "EndsWith" ] do
                    for template in
                        [
                            "s.METHOD(prefix, StringComparison.Ordinal)"
                            "s.METHOD(prefix, comparison)"
                            "s.METHOD(prefix, true, culture)"
                            "s.METHOD((prefix, false, CultureInfo.InvariantCulture))"
                            "s.Trim().METHOD(prefix, StringComparison.OrdinalIgnoreCase)"
                            "_.METHOD(prefix, StringComparison.Ordinal)"
                            "_.METHOD (prefix, false, culture)"
                            "s.METHOD '/'"
                            "s.METHOD('\\n')"
                            "s.METHOD((('/')))"
                            "s.METHOD('/' : char)"
                            "s.METHOD(c : char)"
                            "s.METHOD(c : (char))"
                            "s.METHOD(c : ((System.Char)))"
                            "s.METHOD(c : (global.System.Char))"
                            "s.METHOD(c : System.Char)"
                            "s.METHOD(c : global.System.Char)"
                            "s.METHOD((('/' : char) : System.Char))"
                            "s.Trim().METHOD '/'"
                            "_.METHOD('/')"
                            "_.METHOD '/'"
                            "bytes.AsSpan().METHOD prefix"
                            "(s.AsSpan() : Span<byte>).METHOD p"
                            "(s : ReadOnlySpan<byte>).METHOD p"
                            "(s : (Span<byte>)).METHOD p"
                            "(s : ((System.ReadOnlySpan<byte>))).METHOD p"
                            "(s : (global.System.Span<byte>)).METHOD p"
                            "span.METHOD(p : (ReadOnlySpan<byte>))"
                            "bytes.AsSpan(1, count).METHOD(prefix)"
                            "bytes.AsSpan<byte>().METHOD prefix"
                            "(getBytes ()).AsSpan<byte>().METHOD prefix"
                            "span.METHOD(prefix.AsSpan<byte>())"
                            "span.METHOD(prefix.AsSpan())"
                            "span.METHOD (prefix.AsSpan(1))"
                            "(bytes.AsSpan()).METHOD(prefix.AsSpan())"
                            "ReadOnlySpan<byte>(bytes).METHOD(prefix)"
                            "(ReadOnlySpan<byte> bytes).METHOD prefix"
                            "Span<byte>(bytes).METHOD prefix"
                            "(Span<byte> bytes).METHOD(prefix)"
                            "span.METHOD(ReadOnlySpan<byte>(prefix))"
                            "span.METHOD(ReadOnlySpan<byte> prefix)"
                            "span.METHOD(Span<byte>(prefix))"
                            "span.METHOD(Span<byte> prefix)"
                            "((System.ReadOnlySpan<byte>(bytes))).METHOD ((prefix))"
                            "span.METHOD((global.System.Span<byte> prefix))"
                            "(new System.Span<byte>(bytes)).METHOD prefix"
                            "span.METHOD(new ReadOnlySpan<byte>(prefix))"
                            "Span(bytes).METHOD prefix"
                            "ReadOnlySpan(bytes).METHOD prefix"
                            "span.METHOD(Span(prefix))"
                            "span.METHOD(ReadOnlySpan(prefix))"
                            "(new Span(bytes)).METHOD prefix"
                            "(new ReadOnlySpan(bytes)).METHOD prefix"
                            "span.METHOD(new Span(prefix))"
                            "span.METHOD(new ReadOnlySpan(prefix))"
                            "System.Span(bytes).METHOD prefix"
                            "global.System.ReadOnlySpan(bytes).METHOD prefix"
                            "(new global.System.Span(bytes)).METHOD prefix"
                            "System.MemoryExtensions.METHOD(span, prefix)"
                            "MemoryExtensions.METHOD<byte>(span, prefix)"
                            "METHOD prefix"
                            "s.METHODElse prefix"
                            "s.METHOD"
                        ] do
                        let expression = template.Replace("METHOD", methodName)

                        let result =
                            checkFixture (appFixture "Common") "App.Common" $"let value = {expression}"

                        Expect.isEmpty result.Failures expression
            testCase "piped comparison calls use the same argument exemptions"
            <| fun () ->
                let path = appFixture "Common"

                for methodName in [ "StartsWith"; "EndsWith" ] do
                    for target in [ $"s.{methodName}"; $"(s.Trim().{methodName})" ] do
                        for argument, allowed in
                            [
                                "\"a\"", false
                                "prefix", false
                                "(prefix : string)", false
                                "(c : Other.Char)", false
                                "prefix.AsSpan<byte>().ToString()", false
                                "'a'", true
                                "('a' : char)", true
                                "(c : char)", true
                                "(c : System.Char)", true
                                "(c : global.System.Char)", true
                                "prefix.AsSpan()", true
                                "prefix.AsSpan<byte>()", true
                                "Span(prefix)", true
                                "ReadOnlySpan(prefix)", true
                                "(new Span(prefix))", true
                                "(new ReadOnlySpan(prefix))", true
                                "(prefix, StringComparison.Ordinal)", true
                            ] do
                            for expression in [ $"{argument} |> {target}"; $"{target} <| {argument}" ] do
                                let expected =
                                    if allowed then
                                        [||]
                                    else
                                        [|
                                            $"{path}:2: {methodName} with one string argument must specify StringComparison or explicit ignoreCase and culture arguments."
                                        |]

                                Expect.equal
                                    (checkFixture path "App.Common" $"let value = {expression}").Failures
                                    expected
                                    expression

                    for expression in
                        [
                            $"\"a\" |> (s.{methodName} : string -> bool)"
                            $"(s.{methodName} : string -> bool) <| \"a\""
                        ] do
                        Expect.equal
                            (checkFixture path "App.Common" $"let value = {expression}").Failures
                            [|
                                $"{path}:2: {methodName} with one string argument must specify StringComparison or explicit ignoreCase and culture arguments."
                            |]
                            expression

                    for expression in
                        [
                            $"prefix |> bytes.AsSpan<byte>().{methodName}"
                            $"ReadOnlySpan(bytes).{methodName} <| prefix"
                        ] do
                        Expect.isEmpty (checkFixture path "App.Common" $"let value = {expression}").Failures expression
            testCase "string comparison checks ignore comments and string contents"
            <| fun () ->
                let body =
                    """// s.StartsWith("a")
(* _.EndsWith prefix *)
let text = "s.StartsWith(prefix)"
let other = @"s.EndsWith suffix"
let interpolated = $"s.StartsWith({prefix})"
"""

                Expect.isEmpty
                    (checkFixture (appFixture "Common") "App.Common" body).Failures
                    "only executable calls count"
            testCase "nested string calls report each member at its own source line"
            <| fun () ->
                let path = appFixture "Common"

                let body =
                    """let value =
    text.Trim()
        .StartsWith(
            (if other.EndsWith suffix then prefix else "a"),
            StringComparison.Ordinal)
let other =
    _.EndsWith("b")
"""

                Expect.equal
                    (checkFixture path "App.Common" body).Failures
                    [|
                        $"{path}:5: EndsWith with one string argument must specify StringComparison or explicit ignoreCase and culture arguments."
                        $"{path}:8: EndsWith with one string argument must specify StringComparison or explicit ignoreCase and culture arguments."
                    |]
                    "an allowed outer overload still checks nested arguments and shorthand lambdas"
            testCase "build sources enforce exception and string rules without application layer rules" (fun () ->
                let path = "tools/Build/Fixture.fs"

                for body, message in
                    [
                        "let run () = try () with _ -> ()", "catch-all"
                        "let run () = try () with :? System.InvalidOperationException -> ()",
                        "InvalidOperationException"
                        "let run (s: string) = s.StartsWith(\"a\")", "StartsWith"
                        "let run (s: string) = s.EndsWith(\"a\")", "EndsWith"
                    ] do
                    let result = checkSource path $"module Fixture\n{body}"
                    Expect.equal result.Failures.Length 1 "build sources follow the same structural rules"
                    Expect.stringContains result.Failures[0] message "the expected rule rejects the source"

                let allowed =
                    """module Fixture
open Galatea.Agent
open Galatea.App.Common
let run (s: string) =
    try s.StartsWith("a", System.StringComparison.Ordinal) || s.EndsWith("b", System.StringComparison.Ordinal)
    with _ ->
        // boundary: Report a failed build operation to the command caller.
        false
"""

                Expect.isEmpty (checkSource path allowed).Failures "build tools have no application layer restriction")
            testCase "repository checks include build sources and exclude generated files" (fun () ->
                let root =
                    Path.Combine(Path.GetTempPath(), "galatea-source-check-" + Guid.NewGuid().ToString("N"))

                try
                    Directory.CreateDirectory(Path.Combine(root, "src")) |> ignore
                    let build = Path.Combine(root, "tools", "Build")
                    Directory.CreateDirectory build |> ignore
                    let invalid = "module Fixture\nlet run () = try () with _ -> ()"

                    for directory in [ "obj"; "bin" ] do
                        let generated = Path.Combine(build, directory)
                        Directory.CreateDirectory generated |> ignore
                        File.WriteAllText(Path.Combine(generated, "Generated.fs"), invalid)

                    checkRepository root
                    let fixture = Path.Combine(build, "Fixture.fs")

                    for body in
                        [
                            invalid
                            "module Fixture\nlet run (s: string) = s.StartsWith(\"a\")"
                            "module Fixture\nlet run (s: string) = s.EndsWith(\"a\")"
                        ] do
                        File.WriteAllText(fixture, body)
                        Expect.throws (fun () -> checkRepository root) "build source violations cannot escape the scan"
                finally
                    Directory.Delete(root, true))
            testCase "production sources follow the AST conventions" (fun () -> checkRepository repo)
            testCase "guarded process termination accepts direct calls and matching exit checks"
            <| fun () ->
                for call, exceptionType in
                    [
                        "child.Kill true", "System.InvalidOperationException"
                        "child.Kill(true)", "global.System.InvalidOperationException"
                        "child.Kill()", "InvalidOperationException"
                    ] do
                    let body =
                        $"let stop child =\n    try\n        {call}\n    with :? {exceptionType} when child.HasExited -> ()"

                    for guardedBody in [ body; body.Replace(call, $"if not child.HasExited then {call}") ] do
                        let result = checkFixture (appFixture "Common") "App.Common" guardedBody
                        Expect.isEmpty result.Failures $"the guard allows {call} on the same process"
            testCase "InvalidOperationException catches remain scoped to recoverable operations"
            <| fun () ->
                let path = appFixture "Common"

                for operation, handler in
                    [
                        "()", ":? System.InvalidOperationException when child.HasExited"
                        "child.Kill(true)", ":? InvalidOperationException"
                        "child.Kill(true)", ":? global.System.InvalidOperationException"
                        "invalidOp \"boom\"; child.Kill(true)", ":? InvalidOperationException when child.HasExited"
                        "if other.Check() then child.Kill(true)", ":? InvalidOperationException when child.HasExited"
                        "child.Kill true", ":? InvalidOperationException when other.HasExited"
                    ] do
                    let body = $"let stop child other =\n    try {operation}\n    with {handler} -> ()"
                    let result = checkFixture path "App.Common" body

                    Expect.equal
                        result.Failures
                        [|
                            $"{path}:4: InvalidOperationException may only guard a process Kill with HasExited on the same process or JSON property-name decoding in ToolArguments."
                        |]
                        "report the invalid catch at its source line"
            testCase "the tool argument boundary can catch a JSON property-name decoding failure"
            <| fun () ->
                let path = "src/Galatea.Agent/Loop.fs"

                let body operation =
                    $"let read (property: System.Text.Json.JsonProperty) =\n    try {operation}\n    with :? System.InvalidOperationException -> ValueNone"

                let read = body "ValueSome property.Name"
                Expect.isEmpty (checkFixture path "Agent" read).Failures "allow only the property name access"

                Expect.hasLength
                    (checkFixture "src/Galatea.Agent/Fixture.fs" "Agent" read).Failures
                    1
                    "other files do not get the exception"

                let broad = body "decode property; ValueSome property.Name"
                Expect.hasLength (checkFixture path "Agent" broad).Failures 1 "decoder bugs still propagate"
            testCase "SQL names stored JSON members through StorePath"
            <| fun _ ->
                let offenders =
                    sources ()
                    |> Seq.filter (fun path -> (File.ReadAllText path).Contains "'$.")
                    |> Seq.map (fun path -> Path.GetRelativePath(repo, path).Replace('\\', '/'))
                    |> List.ofSeq

                Expect.isEmpty offenders "Use a StorePath constant, which nameof ties to the stored record member."
            testCase "each layer can open only its permitted namespaces"
            <| fun _ ->
                let namespaces = "App" :: (layerDependencies |> List.map (fun (_, name, _) -> name))

                let body =
                    namespaces
                    |> List.map (fun name -> "open Galatea." + name)
                    |> String.concat "\n"

                for path, ownNamespace, allowed in layerDependencies do
                    let expected =
                        namespaces
                        |> List.indexed
                        |> List.choose (fun (index, name) ->
                            if name = ownNamespace || List.contains name allowed then
                                None
                            else
                                let forbidden =
                                    if ownNamespace = "Agent" && name.StartsWith("App.", StringComparison.Ordinal) then
                                        "App"
                                    else
                                        name

                                Some $"{path}:{index + 2}: forbidden cross-layer reference to Galatea.{forbidden}.")
                        |> List.toArray

                    Expect.equal
                        (checkFixture path ownNamespace body).Failures
                        expected
                        $"namespace dependencies for {path}"
            testCase "declared namespaces must match their directory exactly"
            <| fun _ ->
                let path = appFixture "Tools"

                for wrong in [ "Galatea.App.Providers"; "Galatea.App"; "Galatea.App.Tools.Extra"; "global" ] do
                    let source =
                        $"namespace Galatea.App.Tools\n\nnamespace {wrong}\ntype Example = Example of int"

                    Expect.equal
                        (checkSource path source).Failures
                        [| $"{path}:3: declared namespace {wrong} must match Galatea.App.Tools." |]
                        "report a mismatched declaration at its source line"
            testCase "top-level modules must be named under their directory namespace"
            <| fun _ ->
                let path = appFixture "Tools"
                let result = checkSource path "module Galatea.App.Toolshed.Helper\nlet value = 1"

                Expect.equal
                    result.Failures
                    [|
                        $"{path}:1: declared module Galatea.App.Toolshed.Helper must be under Galatea.App.Tools."
                    |]
                    "a similar prefix in the wrong segment is forbidden"

                Expect.equal
                    (checkSource path "let value = 1").Failures
                    [|
                        $"{path}:1: anonymous module must declare a namespace or module under Galatea.App.Tools."
                    |]
                    "flag implicit file modules"
            testCase "matching declarations and App entry files pass"
            <| fun _ ->
                let path = appFixture "Tools"

                for source in
                    [
                        "namespace Galatea.App.Tools\nmodule Helper =\n    let value = 1"
                        "module Galatea.App.Tools.Helper\nlet value = 1"
                    ] do
                    Expect.isEmpty (checkSource path source).Failures "either declaration fits the directory"

                Expect.isEmpty
                    (checkSource "src/Galatea.App/Program.fs" "module Galatea.App.Program\nlet value = 1").Failures
                    "entry files are outside the layer directory rules"
            testCase "App sublayers cannot open or qualify access to the App root"
            <| fun _ ->
                expectForbidden (appFixture "Tui") "Tui" "Galatea.App" "open Galatea.App"

                expectForbidden (appFixture "Tools") "App.Tools" "Galatea.App" "let load = Galatea.App.Config.load"

                expectForbidden
                    (appFixture "Transport")
                    "App.Transport"
                    "Galatea.App"
                    "let main = global.Galatea.App.Program.main"

                expectForbidden (appFixture "Tui") "Tui" "Galatea.App" "open Galatea.App.Toolshed"
            testCase "allowed App sublayer references and Backend root access pass"
            <| fun _ ->
                let common =
                    "open Galatea.App.Common\nlet read = Galatea.App.Common.BoundedIO.readFile"

                let backend = "open Galatea.App\nlet load = Galatea.App.Config.load"

                Expect.isEmpty (checkFixture (appFixture "Tools") "App.Tools" common).Failures "Tools can use Common"

                Expect.isEmpty
                    (checkFixture (appFixture "Backend") "App.Backend" backend).Failures
                    "Backend can use the App root"
            testCase "Tui cannot use Agent through a qualified type or value"
            <| fun _ ->
                let path = appFixture "Tui"
                expectForbidden path "Tui" "Galatea.Agent" "type Session = Galatea.Agent.Session"
                expectForbidden path "Tui" "Galatea.Agent" "let value = global.Galatea.Agent.Context.value"
            testCase "client and provider layers cannot use the Tools namespace"
            <| fun _ ->
                expectForbidden (appFixture "Tui") "Tui" "Galatea.App.Tools" "open Galatea.App.Tools.FileTools"

                expectForbidden
                    (appFixture "Providers")
                    "App.Providers"
                    "Galatea.App.Tools"
                    "let value = Galatea.App.Tools.ToolSet.read<int>.Value"
            testCase "Tools cannot alias a module in the Providers namespace"
            <| fun _ ->
                expectForbidden
                    (appFixture "Tools")
                    "App.Tools"
                    "Galatea.App.Providers"
                    "module Provider = Galatea.App.Providers.ProviderAdapters"
            testCase "Providers and Tools cannot depend on client layers"
            <| fun _ ->
                expectForbidden
                    (appFixture "Providers")
                    "App.Providers"
                    "Galatea.Protocol"
                    "type ProviderKind = Galatea.Protocol.ProviderKind"

                expectForbidden
                    (appFixture "Tools")
                    "App.Tools"
                    "Galatea.Terminal"
                    "let start = Galatea.Terminal.CommandProcess.Start"

                expectForbidden
                    (appFixture "Tools")
                    "App.Tools"
                    "Galatea.Protocol"
                    "let request = Galatea.Protocol.Protocol.decode maximumBytes input"
            testCase "namespace segments must match at the start of the reference"
            <| fun _ ->
                let body =
                    "open Galatea.Agents\nlet value = Other.Galatea.Agent.value\nlet memberPath = (value).Galatea.App.Tools"

                let result = checkFixture (appFixture "Tui") "Tui" body
                Expect.isEmpty result.Failures "similar names and member paths do not name forbidden namespaces"
        ]
