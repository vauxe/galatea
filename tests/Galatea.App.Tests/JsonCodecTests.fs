module Galatea.App.JsonCodecTests

open System.Threading
open System
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Encodings.Web
open System.Text.Json
open System.Text.Json.Nodes
open Expecto
open FsCheck
open Galatea.App.Common
open Galatea.App.Providers
open Galatea.Protocol

module C = JsonCodec

type Tree =
    | Tip of string
    | Branch of Tree list

let tree =
    C.delay "Tree" (fun self ->
        let tip, writeTip =
            C.case "tip" Tip (C.record id |> C.req "text" (C.refine (C.stringLength 1 8)) id)

        let branch, writeBranch =
            C.case "branch" Branch (C.record id |> C.req "children" (C.list self) id)

        C.tagged "kind" [ tip; branch ] (function
            | Tip text -> writeTip text
            | Branch children -> writeBranch children))

let treeCases =
    [
        """{"text":"🌊","kind":"tip"}""", true
        """{"kind":"branch","children":[{"kind":"tip","text":"ok"}]}""", true
        """{"kind":"other","text":"ok"}""", false
        """{"kind":"tip","text":""}""", false
        """{"kind":"tip","text":"abcdefghi"}""", false
        """{"kind":"tip","children":[]}""", false
        """{"kind":"branch","children":[{"kind":"other"}]}""", false
        """{"kind":"tip","text":"ok","extra":null}""", false
        """{"kind":"branch","children":null}""", false
        """{"text":"ok"}""", false
    ]

type private Settings =
    {
        name: string
        overrideValue: string option option
        count: int
    }

let private settings =
    C.record (fun name value count ->
        {
            name = name
            overrideValue = value
            count = count
        })
    |> C.req "name" C.string _.name
    |> C.opt "override" (C.option C.string) _.overrideValue
    |> C.optDefault "count" 1 (C.refine (C.intRange 0 8)) _.count
    |> C.objectCodec

let private schemaExamples () =
    let samples codec cases =
        let schema = C.toJsonSchema codec

        [
            for raw, expected in cases -> schema, raw, expected, C.decodeText codec raw |> Result.isOk
        ]

    let overflow = (2I ** 1024) - (2I ** 970)

    [
        yield! samples tree treeCases
        yield!
            samples
                settings
                [
                    """{"name":"a"}""", true
                    """{"name":"a","override":null}""", true
                    """{"name":"a","count":9}""", false
                ]
        yield!
            samples
                C.guid
                [
                    "\"" + Guid.Empty.ToString() + "\"", true
                    "\"+0000000-0000-0000-0000-000000000000\"", false
                ]
        yield! samples C.int64 [ "1", true; "-20", true; "1e-100", false; "9223372036854775808", false ]
        yield! samples C.float [ string (overflow - 1I), true; string overflow, false; "1e500", false ]
        yield!
            samples
                C.decimal
                [
                    "79228162514264337593543950335.49", true
                    "79228162514264337593543950335.5", false
                ]
        yield!
            samples (C.refine (C.arrayLength 1 2 C.bool)) [ "[true]", true; "[]", false; "[false,true,false]", false ]
        yield!
            samples
                (C.refine (C.mapSize 0 1 C.int))
                [ """{"ok":2}""", true; """{"a":1,"b":2}""", false; """{"a":null}""", false ]
    ]

let private roundtrip codec value =
    let bytes = C.encodeToBytes codec value
    Expect.equal (C.decodeBytes bytes.Length codec (ReadOnlyMemory bytes)) (Ok value) "UTF-8 round trip"

let private failsAt expected outcome =
    match outcome with
    | Error(e: C.DecodeError) -> Expect.equal e.path expected (e.ToString())
    | Ok _ -> failtest "Malformed input was accepted."

let reflectionDisabledProbe () =
    Expect.isFalse JsonSerializer.IsReflectionEnabledByDefault "STJ reflection must be disabled in the probe"

    Fixtures.withDirectorySync "codec-readers-" (fun root ->
        let config = ClientSettings.initial root |> Result.defaultWith failtest
        Expect.isNone config.saved "bundled first-run configuration"

        let configured =
            Galatea.App.Config.parse
                """{"providers":{"p":{"kind":"openai","key_env":"KEY"}},"model":{"provider":"p","model":"fixture","max_tokens":12}}"""
            |> Result.defaultWith failtest

        Expect.equal (configured.model |> Option.map _.maxOutputTokens) (Some 12L) "configured integer"

        let registered = Path.Combine(root, "registration.json")

        ChatGptCredentials.writeText
            registered
            """{"issuer":"https://auth.openai.com","client_id":"issued-client","subject":"fixture"}"""
        |> Result.defaultWith (fst >> _.message >> failtest)

        let state = ChatGptCredentials.localStatus DateTimeOffset.UtcNow registered
        Expect.equal state.state ChatGptCredentials.LocalState.SignedOut "registration without tokens"

        let pack =
            Galatea.Avatar.CompanionPack.load
                CancellationToken.None
                (Path.Combine(__SOURCE_DIRECTORY__, "Golden", "companion"))

        Expect.equal (pack |> Result.map _.Id) (Ok "golden") "load the complete companion pack"

        use response = new Net.Http.HttpResponseMessage(Net.HttpStatusCode.Unauthorized)

        let fault, _ =
            ProviderErrors.statusFailure ProviderKind.OpenAi response """{"error":{"message":"Unauthorized"}}"""

        Expect.equal fault.kind Galatea.Agent.ProviderErrorKind.Authentication "HTTP status classification"
        Expect.equal fault.message "provider HTTP 401: Unauthorized" "extract the provider's nested message")

let tests =
    testList
        "JsonCodec/unit"
        [
            testCase "enumerations preserve raw values under custom JSON encoders" (fun () ->
                let wire = "a+<b>"
                let codec = C.enumeration [ true, wire ]

                for encoder in [ JavaScriptEncoder.Default; JavaScriptEncoder.UnsafeRelaxedJsonEscaping ] do
                    use output = new MemoryStream()
                    use writer = new Utf8JsonWriter(output, JsonWriterOptions(Encoder = encoder))
                    C.encode codec writer true
                    writer.Flush()
                    let json = Encoding.UTF8.GetString(output.ToArray())
                    use document = JsonDocument.Parse json
                    Expect.equal (document.RootElement.GetString()) wire "the raw wire value survives the encoder"
                    Expect.equal (C.decodeText codec json) (Ok true) "the enum round-trips")

            testCaseTask "non-protocol readers work with STJ reflection disabled"
            <| fun () ->
                task {
                    let start = ProcessStartInfo("dotnet", UseShellExecute = false)
                    start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Galatea.App.Tests.dll"))
                    start.ArgumentList.Add("--json-readers-probe")
                    start.Environment["DOTNET_SYSTEM_TEXT_JSON_IS_REFLECTION_ENABLED_BY_DEFAULT"] <- "false"
                    start.Environment["DOTNET_EnableDiagnostics"] <- "0"
                    use child = Process.Start start |> nonNull

                    try
                        do! child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds 30.)
                        Expect.equal child.ExitCode 0 "reflection-disabled probe"
                    finally
                        if not child.HasExited then
                            child.Kill(true)
                }
            testCase "configuration and frozen profiles require integer literals"
            <| fun () ->
                for token in [ "1.0"; "1e1" ] do
                    let model =
                        """{"providers":{"p":{"kind":"openai","key_env":"KEY"}},"model":{"provider":"p","model":"m","max_tokens":"""
                        + token
                        + "}}"

                    let hooks = """{"hooks":{"stop":[{"command":"true","timeout_ms":""" + token + "}]}}"

                    for raw, path in [ model, "$.model.max_tokens"; hooks, "$.hooks.stop[0].timeout_ms" ] do
                        Expect.equal
                            (Galatea.App.Config.parse raw |> Result.map ignore)
                            (Error(path + " has the wrong value type"))
                            raw

                    let settings: Galatea.Agent.Settings =
                        {
                            providerProfile =
                                Some(
                                    """{"name":"p","definition":{"kind":"openai","key_env":"KEY"},"context_window":128,"max_tokens":"""
                                    + token
                                    + "}"
                                )
                            instructions = None
                            model = "m"
                            effort = None
                            workspace = Galatea.Agent.Workspace.None
                            profile = None
                            rawPrompt = false
                            tools = Set.empty
                            mode = Galatea.Agent.PermissionMode.Auto
                        }

                    Expect.equal
                        (Galatea.App.Config.sessionModel settings |> Result.map ignore)
                        (Error "$.max_tokens has the wrong value type")
                        token
            testCase "recursive encoders and readers share the same container depth limit"
            <| fun () ->
                // Each branch adds an object and a children array. The empty branch is two containers deep.
                let nest count =
                    List.fold (fun child _ -> Branch [ child ]) (Branch []) [ 1..count ]

                let atLimit = nest 31
                roundtrip tree atLimit
                let tooDeep = nest 32

                for options in [ C.compact; C.indented ] do
                    Expect.throwsT<InvalidOperationException>
                        (fun () -> C.writeString options (fun w -> C.encode tree w tooDeep) |> ignore)
                        "writer depth"

                let raw = """{"kind":"branch","children":[""" + C.encodeToString tree atLimit + "]}"
                C.decodeText tree raw |> failsAt "$"

                Expect.isError
                    (C.decodeBytes raw.Length tree (ReadOnlyMemory(Encoding.UTF8.GetBytes raw)))
                    "UTF-8 depth"

                let deepElement = JsonElement.Parse(raw, JsonDocumentOptions(MaxDepth = 128))
                Expect.isError (C.decode C.rawJson deepElement) "external DOM depth"

                Expect.throwsT<ArgumentException>
                    (fun () -> C.encodeToBytes C.rawJson deepElement |> ignore)
                    "raw DOM writer depth"
            testCase "writers reject duplicate raw members, malformed map keys and invalid defaults"
            <| fun () ->
                let duplicate = JsonElement.Parse """[{"a":1,"\u0061":2}]"""

                Expect.throwsT<ArgumentException>
                    (fun () -> C.encodeToBytes C.rawJson duplicate |> ignore)
                    "nested raw object"

                for surrogate in [ 0xD800; 0xDC00 ] do
                    let keys = Map.ofList [ String(char surrogate, 1), 1; "�", 2 ]

                    Expect.throwsT<EncoderFallbackException>
                        (fun () -> C.encodeToBytes (C.map C.int) keys |> ignore)
                        "invalid UTF-16 key"

                Expect.throwsT<ArgumentException>
                    (fun () -> C.record id |> C.optDefault "count" -1 (C.refine (C.intRange 0 8)) id |> ignore)
                    "default outside range"

                Expect.throwsT<EncoderFallbackException>
                    (fun () ->
                        C.record id
                        |> C.optDefault "text" (String(char 0xD800, 1)) C.string id
                        |> ignore)
                    "default string must survive encoding"
            testCase "records distinguish missing, null, a value and an omitted default"
            <| fun () ->
                for value in [ None; Some None; Some(Some "中文") ] do
                    roundtrip
                        settings
                        {
                            name = "a"
                            overrideValue = value
                            count = 1
                        }

                Expect.equal
                    (C.encodeToString
                        settings
                        {
                            name = "a"
                            overrideValue = Some None
                            count = 1
                        })
                    """{"name":"a","override":null}"""
                    "shape"

                C.decodeText settings """{"name":"a","count":9}""" |> failsAt "$.count"

                C.decodeText settings """{"name":"a","count":2,"count":3}"""
                |> failsAt "$.count"

                C.decodeText settings """{"name":"a","spare":false}""" |> failsAt "$.spare"
                C.decodeText settings "{}" |> failsAt "$.name"
            testCase "UTF-8 byte ceiling includes whitespace and string length counts Unicode scalars"
            <| fun () ->
                let codec = C.refine (C.stringLength 1 1)
                let bytes = Encoding.UTF8.GetBytes "\"🌊\" "
                Expect.equal (C.decodeBytes bytes.Length codec (ReadOnlyMemory bytes)) (Ok "🌊") "at the byte limit"
                C.decodeBytes (bytes.Length - 1) codec (ReadOnlyMemory bytes) |> failsAt "$"
                C.decodeBytes 4 C.string (ReadOnlyMemory [| 34uy; 255uy; 34uy |]) |> failsAt "$"
                C.decodeText C.string "\"\\uDEAD\"" |> failsAt "$"
            testCase "maps, arrays and raw values reject repeated names at the offending path"
            <| fun () ->
                let raw = """{"a.b":[{"nested":1,"n\u0065sted":2}]}"""
                C.decodeText C.rawJson raw |> failsAt "$[\"a.b\"][0].nested"

                C.decodeText (C.map (C.array (C.dict C.int))) raw
                |> failsAt "$[\"a.b\"][0].nested"

                C.decodeText (C.refine (C.mapSize 0 1 C.bool)) """{"a":true,"b":false}"""
                |> failsAt "$"

                C.decodeText (C.refine (C.arrayLength 1 2 C.int)) "[]" |> failsAt "$"
                let value = JsonElement.Parse """{"body":[true,2]}"""

                let copy =
                    C.decodeBytes 256 C.rawJson (ReadOnlyMemory(C.encodeToBytes C.rawJson value))
                    |> Result.defaultWith (string >> failtest)

                Expect.isTrue (JsonElement.DeepEquals(copy, value)) "raw element survives source document disposal"
            testCase "scalar and collection round trips"
            <| fun () ->
                roundtrip C.int Int32.MaxValue
                roundtrip C.int64 Int64.MinValue
                roundtrip C.float Double.Epsilon
                roundtrip C.decimal Decimal.MaxValue
                roundtrip C.guid (Guid.Parse "42000000-0000-0000-0000-0000000000ff")
                roundtrip (C.map (C.array (C.option C.string))) (Map.ofList [ "", [| None; Some "🌊" |] ])

                for n in [ "1.0"; "100e-2"; "1e0" ] do
                    C.decodeText C.int n |> failsAt "$"

                for n in [ "0e2147483648"; "0e-2147483649"; "9223372036854775808" ] do
                    C.decodeText C.int n |> failsAt "$"
                    let bytes = Encoding.UTF8.GetBytes n
                    C.decodeBytes bytes.Length C.int64 (ReadOnlyMemory bytes) |> failsAt "$"

                for n in [ "1.000000000000000000000000000001"; "2147483648"; "1e-100" ] do
                    C.decodeText C.int n |> failsAt "$"

                C.decodeText C.float "1e400" |> failsAt "$"

                C.validate (fun i -> if i % 2 = 0 then Ok i else Error "must be even") C.int (JsonElement.Parse "3")
                |> failsAt "$"

                Check.One(
                    Config.QuickThrowOnFailure.WithMaxTest(100).WithQuietOnSuccess(true),
                    fun (xs: int option list) ->
                        let codec = C.list (C.option C.int)
                        C.decodeText codec (C.encodeToString codec xs) = Ok xs
                )
            testCase "recursive tagged alternatives share their discriminator and closed record shape"
            <| fun () ->
                roundtrip tree (Branch [ Tip "t"; Branch [] ])

                let expected =
                    JsonNode.Parse
                        """{
                "$schema":"https://json-schema.org/draft/2020-12/schema","$ref":"#/$defs/Tree",
                "$defs":{"Tree":{"oneOf":[
                    {"type":"object","properties":{"text":{"allOf":[{"type":"string"},{"minLength":1,"maxLength":8}]},"kind":{"const":"tip"}},"required":["text","kind"],"additionalProperties":false},
                    {"type":"object","properties":{"children":{"type":"array","items":{"$ref":"#/$defs/Tree"}},"kind":{"const":"branch"}},"required":["children","kind"],"additionalProperties":false}
                ]}}}"""

                Expect.isTrue (JsonNode.DeepEquals(C.toJsonSchema tree, expected)) "complete Draft 2020-12 schema"

                for _, raw, expected, accepted in schemaExamples () do
                    Expect.equal accepted expected raw

                C.decodeText tree """{"kind":"branch","children":[{"kind":"bad"}]}"""
                |> failsAt "$.children[0].kind"

                C.decodeText tree """{"kind":"tip","text":"ok","kind":"tip"}"""
                |> failsAt "$.kind"
            testCase "legacy group presets retain all three reasoning effort states byte for byte"
            <| fun () ->
                let root = TestPaths.temporaryPath "codec-preset-"
                Directory.CreateDirectory root |> ignore

                try
                    for effort in [ None; Some None; Some(Some "high") ] do
                        let preset: GroupPreset =
                            {
                                name = "fixture"
                                title = "组"
                                members =
                                    [
                                        {
                                            handle = "lead"
                                            role_prompt = Some "plan"
                                            profile = None
                                            is_coordinator = true
                                            workspace = GroupWorkspace.None
                                            provider = None
                                            model = None
                                            reasoning_effort = Change.ofOverride effort
                                        }
                                    ]
                            }

                        let path = Path.Combine(root, "groups", "fixture.json")

                        let tail =
                            match effort with
                            | None -> ""
                            | Some None -> ""","reasoning_effort":null"""
                            | Some(Some value) -> ""","reasoning_effort":""" + TestJson.text value

                        let legacy =
                            """{"name":"fixture","title":"\u7EC4","members":[{"handle":"lead","role_prompt":"plan","is_coordinator":true,"workspace":"none" """
                                .TrimEnd()
                            + tail
                            + "}]}"

                        Directory.CreateDirectory(Path.GetDirectoryName(path) |> nonNull) |> ignore
                        File.WriteAllText(path, legacy)
                        Expect.equal (Backend.GroupPresets.get root preset.name) (Ok preset) "read legacy file"
                        Expect.equal (Backend.GroupPresets.save root preset) (Ok preset) "save"
                        Expect.equal (File.ReadAllText path) legacy "legacy bytes"
                finally
                    Directory.Delete(root, true)
            testCase "frozen model bindings keep the existing content digest input"
            <| fun () ->
                for window in [ ""; """, "context_window":64000""" ] do
                    let raw =
                        """{"providers":{"p":{"kind":"openai","key_env":"KEY"}},"model":{"provider":"p","model":"test" """
                        + window
                        + "}}"

                    let config = Galatea.App.Config.parse raw |> Result.defaultWith failtest
                    let snapshot = Galatea.App.Config.snapshotModel config.model |> Option.get

                    let model = config.model.Value

                    let expected =
                        """{"name":"p","definition":{"kind":"openai","base_url":"https://api.openai.com/v1","key_env":"KEY"},"max_tokens":"""
                        + string model.maxOutputTokens
                        + ""","context_window":"""
                        + string model.contextWindow
                        + (if window = "" then
                               ""","context_window_auto":true}"""
                           else
                               "}")

                    Expect.equal snapshot expected "legacy byte ordering and omissions"
            testCase "shell diagnostics keep the legacy option, union and tuple representation"
            <| fun () ->
                let pretty (raw: string) =
                    let value = JsonElement.Parse(raw)
                    C.writeString C.indented value.WriteTo

                for shell in
                    [
                        None
                        Some(Galatea.Tui.ShellMetadata.Running "ls")
                        Some(
                            Galatea.Tui.ShellMetadata.Completed
                                {
                                    command = "ls"
                                    outcome = None
                                    warnings = [ "x" ]
                                    outputRange = (3, 5)
                                }
                        )
                        Some(Galatea.Tui.ShellMetadata.Retained None)
                        Some(Galatea.Tui.ShellMetadata.Retained(Some(1, 2)))
                    ] do
                    Expect.equal
                        (Galatea.Tui.ItemPanel.metadataText (Some false) false shell)
                        (let body =
                            match shell with
                            | None -> "null"
                            | Some(Galatea.Tui.ShellMetadata.Running _) -> """{"$type":"Running","command":"ls"}"""
                            | Some(Galatea.Tui.ShellMetadata.Completed _) ->
                                """{"$type":"Completed","Item":{"command":"ls","outcome":null,"warnings":["x"],"outputRange":{"Item1":3,"Item2":5}}}"""
                            | Some(Galatea.Tui.ShellMetadata.Retained None) ->
                                """{"$type":"Retained","outputRange":null}"""
                            | Some(Galatea.Tui.ShellMetadata.Retained(Some _)) ->
                                """{"$type":"Retained","outputRange":{"Item1":1,"Item2":2}}"""

                         pretty ("""{"starts_turn":false,"awaiting_approval":false,"shell":""" + body + "}"))
                        "pretty JSON"
            testCase "configuration file bytes match the existing disk writer"
            <| fun () ->
                let doc: ConfigDto =
                    {
                        providers =
                            Some(
                                Map.ofList
                                    [
                                        "模型",
                                        {
                                            kind = "openai"
                                            base_url = None
                                            key_env = Some "K"
                                            key_file = None
                                            auth_file = None
                                        }
                                    ]
                            )
                        model =
                            Some
                                {
                                    provider = "模型"
                                    model = "🌊"
                                    max_tokens = Some 8L
                                    context_window = Some 32L
                                    reasoning_effort = None
                                    reasoning_summary = Some "auto"
                                }
                        classifier_model = None
                        shell = Some { pass_env = Some [] }
                        mcp =
                            Some
                                [
                                    {
                                        prefix = "tool"
                                        required = Some false
                                        auth = Some { env = Some "A"; file = None }
                                        command = None
                                        args = None
                                        env = None
                                        url = Some "https://example.test"
                                    }
                                ]
                        permissions =
                            Some
                                {
                                    mode = Some "ask"
                                    allow_unsandboxed = Some false
                                    allow = Some []
                                    ask = None
                                    deny = None
                                }
                        hooks =
                            Some
                                {
                                    pre_tool_use =
                                        Some
                                            [
                                                {
                                                    matcher = None
                                                    command = "x"
                                                    timeout_ms = Some 12L
                                                }
                                            ]
                                    post_tool_use = None
                                    stop = Some []
                                }
                    }

                let bytes =
                    C.writeBytes C.indented (fun w -> C.encode Galatea.App.Config.documentFile w doc)

                Expect.equal
                    bytes
                    (let expected =
                        JsonElement.Parse
                            """{"providers":{"模型":{"kind":"openai","key_env":"K"}},"model":{"provider":"模型","model":"🌊","max_tokens":8,"context_window":32,"reasoning_summary":"auto"},"shell":{"pass_env":[]},"mcp":[{"prefix":"tool","required":false,"auth":{"env":"A"},"url":"https://example.test"}],"permissions":{"mode":"ask","allow_unsandboxed":false,"allow":[]},"hooks":{"pre_tool_use":[{"command":"x","timeout_ms":12}],"stop":[]}}"""

                     C.writeBytes C.indented expected.WriteTo)
                    "including ordering, escaping and omission"

                Expect.equal
                    (C.decodeBytes bytes.Length Galatea.App.Config.documentFile (ReadOnlyMemory bytes))
                    (Ok doc)
                    "static reader"
        ]
