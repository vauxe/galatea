module Galatea.App.HostConfigurationTests

open Galatea.Core
open Galatea.App.Fixtures
open Expecto
open System
open System.IO
open Galatea.App.Common
open Galatea.App.Providers
open Galatea.App.Tools
open Galatea.Protocol

let private keyFileConfig kind path fields =
    let encoded = TestJson.text path
    $"""{{"providers":{{"main":{{"kind":"%s{kind}","key_file":%s{encoded}%s{fields}}}}},"model":{{"provider":"main","model":"test"}}}}"""

let private keyFileTests =
    testList
        "API key files"
        [
            testCase "configuration accepts one file reference for API key providers"
            <| fun () ->
                Fixtures.withDirectorySync "galatea-key-config-" (fun directory ->
                    let path = AgentDirectory.apiKeyPath directory "main" |> ok

                    for dialect in [ ApiKeyDialect.Anthropic; ApiKeyDialect.OpenAi; ApiKeyDialect.OpenAiCompat ] do
                        let kind = dialect.kind
                        let configured = Config.parse (keyFileConfig kind.key path "") |> ok

                        let expected =
                            ProviderDefinition.ApiKey(dialect, kind.defaultBaseUrl, CredentialSource.File path)

                        Expect.equal configured.providers["main"] expected kind.key

                        let settings: Galatea.Agent.Settings =
                            {
                                providerProfile = Config.ModelBindings().Snapshot configured.model
                                instructions = None
                                model = "test"
                                effort = None
                                workspace = Galatea.Agent.Workspace.Dir(directory, WorkspaceAccess.ReadWrite)
                                extraDirs = []
                                profile = None
                                rawPrompt = false
                                tools = Set.empty
                                mode = PermissionMode.Default
                                escalation = EscalationPolicy.Auto
                            }

                        Expect.equal
                            ((Config.ModelBindings().Read settings |> ok |> Option.get).definition)
                            expected
                            "saved profile"

                    for kind, file, fields in
                        [
                            "openai", path, ""","key_env":"KEY" """
                            "anthropic", path, ""","auth_file":"/auth.json" """
                            "chatgpt", path, ""
                            "openai-compat", "relative.key", ""
                            "openai", path + "\u0000", ""
                        ] do
                        Expect.isError (Config.parse (keyFileConfig kind file fields)) "invalid credential reference"

                    Expect.isError
                        (Config.parse """{"providers":{"main":{"kind":"openai"}}}""")
                        "missing credential source"

                    let alias = Path.Combine(directory, "alias.key")
                    File.CreateSymbolicLink(alias, path) |> ignore
                    Expect.isError (Config.parse (keyFileConfig "openai" alias "")) "dangling symbolic link")

            testCase "API key writes create distinct private files and reject unsafe input"
            <| fun () ->
                Fixtures.withDirectorySync "galatea-key-file-" (fun directory ->
                    let privateMode = UnixFileMode.UserRead ||| UnixFileMode.UserWrite
                    let write = ApiKeyStore.write directory "main"
                    let path = write "  test-original  " |> ok
                    Expect.equal (Path.GetDirectoryName path) (Path.Combine(directory, "keys")) "managed directory"
                    Expect.equal (File.GetUnixFileMode path) privateMode "mode 0600"
                    let parent = Path.GetDirectoryName path |> nonNull
                    Expect.equal (File.GetUnixFileMode parent) (privateMode ||| UnixFileMode.UserExecute) "mode 0700"
                    let pending = write "test-replacement" |> ok
                    Expect.notEqual pending path "each attempt owns a fresh file"
                    Expect.equal (ApiKeyStore.read path |> ok) "test-original" "live reference still reads original"
                    Expect.equal (ApiKeyStore.read pending |> ok) "test-replacement" "pending reference reads new key"

                    for name in [ ""; "."; "../../outside"; "/outside"; "sub/file"; String.replicate 65 "a" ] do
                        Expect.isError (AgentDirectory.apiKeyPath directory name) "provider cannot escape keys"

                    for key in [ "  "; "test\u0000secret"; "test\nsecret"; String.replicate 8193 "é" ] do
                        Expect.isError (write key) "invalid key leaves current file intact"

                    Expect.equal (ApiKeyStore.read path |> ok) "test-original" "invalid writes leave original intact"

                    File.SetUnixFileMode(path, UnixFileMode.UserRead)
                    Expect.isOk (ApiKeyStore.check path) "owner read-only is accepted"
                    File.SetUnixFileMode(path, privateMode ||| UnixFileMode.GroupRead)
                    Expect.isError (ApiKeyStore.check path) "group-readable file is refused"
                    File.SetUnixFileMode(path, privateMode ||| UnixFileMode.UserExecute)
                    Expect.isError (ApiKeyStore.check path) "executable file is refused"
                    File.SetUnixFileMode(path, privateMode)
                    Expect.isError (ApiKeyStore.check parent) "directory is refused"

                    let alias = Path.Combine(directory, "alias")
                    Directory.CreateSymbolicLink(alias, parent) |> ignore

                    let linkError =
                        Error "API key file must not traverse symbolic links or reparse points."

                    let aliased = Path.Combine(alias, Path.GetFileName path)
                    Expect.equal (ApiKeyStore.read aliased) linkError "read refuses linked parent of an existing key"

                    let linkedHome = Path.Combine(directory, "linked-home")
                    Directory.CreateSymbolicLink(linkedHome, directory) |> ignore
                    Expect.isError (ApiKeyStore.write linkedHome "other" "test-key") "write refuses linked ancestor"

                    let linked = Path.Combine(parent, "linked.key")
                    File.CreateSymbolicLink(linked, path) |> ignore
                    Expect.equal (ApiKeyStore.read linked) linkError "linked key is refused"

                    for entry in [ linked; aliased ] do
                        match
                            BoundedIO.tryFile (fun () ->
                                use stream = BoundedIO.openDirectNoFollowPath entry in stream.Length)
                        with
                        | Error failure ->
                            Expect.isTrue (BoundedIO.isSymlinkLoop failure) "descriptor walk refuses link"
                        | Ok _ -> failtest "descriptor walk followed a link"

                    Expect.isError (ApiKeyStore.discard linked) "unsafe cleanup reports refusal"
                    Expect.isError (ApiKeyStore.discard parent) "deletion failure reaches caller"

                    Expect.equal
                        (ApiKeyStore.discard (Path.Combine(parent, "missing")))
                        (Ok())
                        "missing key is already discarded"

                    Expect.isOk (ApiKeyStore.write directory "linked" "test-key") "fresh path avoids the legacy link"
                    Expect.equal (ApiKeyStore.read path |> ok) "test-original" "target was untouched"

                    for bytes in
                        [
                            [| 0xffuy |]
                            Utf8.encode "   "
                            Utf8.encode "test\rsecret"
                            Array.zeroCreate 16385
                        ] do
                        File.WriteAllBytes(path, bytes)
                        Expect.isError (ApiKeyStore.check path) "invalid contents are refused")

            testCase "settings reports live local readiness and serializes only references"
            <| fun () ->
                Fixtures.withDirectorySync "galatea-key-settings-" (fun directory ->
                    let path = AgentDirectory.apiKeyPath directory "main" |> ok
                    let raw = keyFileConfig "openai" path ""
                    File.WriteAllText(Config.configurationPath directory, raw)
                    let settings = ClientSettings.State(directory, Config.parse raw |> ok)
                    let snapshot () = settings.Get(None, []) |> ok

                    let readiness () =
                        (snapshot ()).provider_readiness["main"]

                    Expect.isFalse (readiness ()).credential_present "file starts missing"

                    let secret = "fixture-internal-secret"
                    File.Move(ApiKeyStore.write directory "main" secret |> ok, path)
                    let ready = snapshot ()
                    Expect.isTrue ready.provider_readiness["main"].credential_present "local read check succeeds"
                    Expect.equal (ready.saved |> Option.bind _.key_file) (Some path) "only the file reference is sent"
                    let encoded = TestJson.text ready

                    Expect.isFalse
                        (encoded.Contains(secret, StringComparison.Ordinal))
                        "serialized settings omit the key"

                    File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.OtherRead)
                    Expect.isFalse (readiness ()).credential_present "permission changes invalidate readiness")
        ]

let private mcpHttpTests =
    let parse fields =
        Config.parse ("{\"mcp\":[{\"prefix\":\"remote\"," + fields + "}]}")

    let secure fields =
        parse ("\"url\":\"https://example.test/mcp\"," + fields)

    let refuses field verdict =
        match verdict with
        | Error reason -> Expect.stringContains reason field "config error points to the invalid field"
        | Ok _ -> failtestf "Accepted invalid MCP config at %s." field

    testList
        "HTTP MCP settings"
        [
            testCase "protects environment references from shell inheritance"
            <| fun () ->
                let raw =
                    """{"mcp":[{"prefix":"remote","url":"https://example.test/mcp","headers":[{"name":"X-Api-Key","env":"http_key"},{"name":"X-Client","value":"Galatea"}]},{"prefix":"static","url":"https://another.test/mcp","auth":{"env":"legacy_token"}}]}"""

                let config = Config.parse raw |> ok

                Expect.equal (Config.secretEnvironment config) (set [ "HTTP_KEY"; "LEGACY_TOKEN" ]) "secret names"

                Expect.isOk
                    (secure """"headers":[{"name":"Authorization","value":"Bearer fixture"}]""")
                    "a custom Authorization header is available without an auth mode"

            testCase "validates custom header limits and prevents conflicts with transport headers"
            <| fun () ->
                for name in
                    [
                        "Host"
                        "Content-Length"
                        "Transfer-Encoding"
                        "Connection"
                        "Proxy-Authorization"
                        "Upgrade"
                        "TE"
                        "Trailer"
                        "Invalid Name"
                        "X-猫"
                        String.replicate 129 "X"
                    ] do
                    secure ("\"headers\":[{\"name\":" + TestJson.text name + ",\"value\":\"test\"}]")
                    |> refuses "$.mcp[0].headers[0].name"

                for options, field in
                    [
                        """"headers":[{"name":"X-Key","value":"test"},{"name":"x-key","value":"other"}]""", "headers"
                        """"headers":[{"name":"X-Key","env":"0TOKEN"}]""", "headers[0].env"
                        """"headers":[{"name":"X-Key","file":"relative.txt"}]""", "headers[0].file"
                        """"headers":[{"name":"X-Key","value":"secret\r\n"}]""", "headers[0].value"
                        """"headers":[{"name":"X-Key","value":"secret\u0085"}]""", "headers[0].value"
                        """"auth":{"env":"TOKEN"},"headers":[{"name":"Authorization","value":"test"}]""",
                        "headers[0].name"
                    ] do
                    secure options |> refuses ("$.mcp[0]." + field)

                let value = TestJson.text (String.replicate 8192 "é")
                let excess = TestJson.text (String.replicate 8193 "é")

                let header literal =
                    secure ("\"headers\":[{\"name\":\"X-Size\",\"value\":" + literal + "}]")

                Expect.isOk (header value) "16384 UTF-8 bytes"
                header excess |> refuses "$.mcp[0].headers[0].value"

                let headers =
                    [ 1..33 ] |> List.map (fun i -> $"""{{"name":"X-Key-{i}","value":"test"}}""")

                secure ("\"headers\":[" + String.concat "," headers + "]")
                |> refuses "$.mcp[0].headers"
        ]

let tests =
    testList
        "host configuration"
        [
            testList
                "unit"
                [
                    keyFileTests
                    mcpHttpTests
                    testCase "Settings.Get reports an incompatible project effort without refusing the binding"
                    <| fun () ->
                        Fixtures.withDirectorySync "galatea-project-effort-" (fun workdir ->
                            let home = Path.Combine(workdir, "home")
                            AgentDirectory.initialize home

                            let raw =
                                """{"providers":{"main":{"kind":"anthropic","key_env":"FIXTURE_KEY"}},"model":{"provider":"main","model":"claude-opus-5-5","reasoning_effort":"high"}}"""

                            File.WriteAllText(Config.configurationPath home, raw)
                            let config = Config.parse raw |> ok
                            let settings = ClientSettings.State(home, config)
                            let project = Directory.CreateDirectory(Path.Combine(workdir, ".galatea"))

                            File.WriteAllText(
                                Path.Combine(project.FullName, "config.json"),
                                """{"reasoning_effort":"ultra"}"""
                            )

                            let binding = Config.projectModel home workdir config |> ok |> Option.get
                            Expect.equal binding.reasoningEffort (Some "ultra") "project config resolves"

                            let view = settings.Get(Some workdir, []) |> ok

                            Expect.equal
                                (view.project |> Option.bind _.reasoning_effort)
                                (Some "ultra")
                                "project effort"

                            match view.notices with
                            | Some [ notice ] ->
                                Expect.stringContains notice "Project model reasoning_effort 'ultra'" "project notice"
                            | _ -> failtest "Expected one project effort notice")

                    testCase "Session model resolution refuses invalid profiles and retains each binding"
                    <| fun () ->
                        let settings: Galatea.Agent.Settings =
                            {
                                providerProfile = Some "invalid JSON"
                                instructions = None
                                model = "first"
                                effort = Some "low"
                                workspace = Galatea.Agent.Workspace.Dir("/tmp", WorkspaceAccess.ReadWrite)
                                extraDirs = []
                                profile = None
                                rawPrompt = false
                                tools = Set.empty
                                mode = PermissionMode.Default
                                escalation = EscalationPolicy.Auto
                            }

                        Expect.isError (Config.ModelBindings().Read settings) "malformed storage is a refusal"

                        let config =
                            Config.parse
                                """{"providers":{"main":{"kind":"openai","key_env":"KEY"}},"model":{"provider":"main","model":"default"}}"""
                            |> ok

                        let profile = Config.ModelBindings().Snapshot config.model

                        let first =
                            { settings with
                                providerProfile = profile
                            }

                        let second =
                            { first with
                                model = "second"
                                effort = Some "high"
                            }

                        let resolve settings =
                            Config.ModelBindings().Read settings |> ok |> Option.get

                        Expect.equal
                            ((resolve first).model, (resolve first).reasoningEffort)
                            ("first", Some "low")
                            "first binding"

                        Expect.equal
                            ((resolve second).model, (resolve second).reasoningEffort)
                            ("second", Some "high")
                            "shared profile retains new overrides"

                    testCase "unmarked v1 profiles and explicit 128000 remain explicit on model switches"
                    <| fun () ->
                        let raw =
                            """{"providers":{"main":{"kind":"openai","key_env":"KEY"}},"model":{"provider":"main","model":"gpt-5.4","context_window":128000}}"""

                        let config = Config.parse raw |> ok
                        let profile = Config.ModelBindings().Snapshot config.model |> Option.get
                        Expect.isFalse (profile.Contains "context_window_auto") "explicit profile keeps the v1 shape"

                        for stored in
                            [
                                profile
                                profile.Replace(
                                    "\"context_window\"",
                                    "\"context_window_auto\":false,\"context_window\""
                                )
                            ] do
                            let settings: Galatea.Agent.Settings =
                                {
                                    providerProfile = Some stored
                                    instructions = None
                                    model = "gpt-5.4"
                                    effort = None
                                    workspace = Galatea.Agent.Workspace.None
                                    extraDirs = []
                                    profile = None
                                    rawPrompt = false
                                    tools = Set.empty
                                    mode = PermissionMode.Default
                                    escalation = EscalationPolicy.Auto
                                }

                            let frozen = Config.ModelBindings().Read settings |> ok

                            let changed =
                                Config.selectModel
                                    (fun _ _ -> Some 777_777L)
                                    config
                                    frozen
                                    None
                                    (Some "gpt-6.2-sol")
                                    None
                                |> ok
                                |> Option.get

                            Expect.equal
                                changed.window
                                (ContextWindow.Explicit 128_000L)
                                "explicit survives advertised and official defaults"
                    testCase "offline windows require an official endpoint and match product-specific families"
                    <| fun () ->
                        let check (preset: ProviderPreset) endpoint slug expected =
                            Expect.equal
                                (ModelWindows.officialDefault preset.kind endpoint slug)
                                expected
                                (endpoint + " " + slug)

                        for preset, slug, total in
                            [
                                ProviderPresets.chatGpt, "gpt-daybreak-red-latest", 128_000L
                                ProviderPresets.chatGpt, "gpt-6.2-sol", 272_000L
                                ProviderPresets.chatGpt, "gpt-6.1-terra", 500_000L
                                ProviderPresets.openAi, "gpt-6.1-terra", 1_050_000L
                                ProviderPresets.openAi, "gpt-5.4-2026-09-01", 1_050_000L
                                ProviderPresets.openAi, "gpt-5.5", 1_050_000L
                                ProviderPresets.openAi, "gpt-5.4-prototype", 128_000L
                                ProviderPresets.openAi, "gpt-5.5-2026-02-30", 128_000L
                                ProviderPresets.anthropic, "claude-opus-4-5-20251101", 128_000L
                                ProviderPresets.anthropic, "claude-opus-4-6-invented", 128_000L
                                ProviderPresets.openAi, "gpt-5.4-mini", 400_000L
                                ProviderPresets.openAi, "gpt-5.4-invented", 128_000L
                                ProviderPresets.openAi, "gpt-4.1-mini", 128_000L
                                ProviderPresets.openAi, "o3-pro", 128_000L
                                ProviderPresets.anthropic, "claude-opus-4-6", 1_000_000L
                                ProviderPresets.anthropic, "claude-opus-4-5", 128_000L
                                ProviderPresets.deepSeek, "deepseek-flash", 1_048_576L
                                ProviderPresets.gemini, "gemini-3.8-flash", 1_048_576L
                                ProviderPresets.qwen, "qwen-plus", 128_000L
                                ProviderPresets.qwen, "qwen-plus-2025-12-01", 128_000L
                                ProviderPresets.qwen, "qwen3.5-plus", 128_000L
                                ProviderPresets.qwen, "qwen3.8-flash", 1_000_000L
                                ProviderPresets.qwen, "qwen3.5-custom", 128_000L
                                ProviderPresets.qwen, "qwen-max-2025-01-25", 128_000L
                                ProviderPresets.qwen, "qwen-long", 128_000L
                                ProviderPresets.kimi, "kimi-k2.6", 128_000L
                                ProviderPresets.kimi, "kimi-k2.5", 128_000L
                                ProviderPresets.glm, "glm-5.4", 1_000_000L
                                ProviderPresets.glm, "glm-4.5", 128_000L
                                ProviderPresets.grok, "grok-4.7", 500_000L
                                ProviderPresets.grok, "grok-4-0709", 128_000L
                            ] do
                            for endpoint in
                                [
                                    defaultArg preset.baseUrl preset.kind.defaultBaseUrl
                                    yield! ProviderPresets.internationalEndpoint preset |> Option.toList
                                ] do
                                check preset endpoint slug total
                                check preset (endpoint + "/custom") slug 128_000L

                            check preset "https://private.example/v1" slug 128_000L

                    testCase "unsandboxed command policy accepts strict booleans and reloads in existing settings"
                    <| fun () ->
                        for source in
                            [
                                "{}"
                                """{"permissions":{}}"""
                                """{"permissions":{"allow_unsandboxed":true}}"""
                            ] do
                            Expect.isTrue (Config.parse source |> ok).permissions.allowUnsandboxed source

                        let disabled = """{"permissions":{"allow_unsandboxed":false}}"""
                        Expect.isFalse (Config.parse disabled |> ok).permissions.allowUnsandboxed "explicitly disabled"

                        for invalid in [ "null"; "0"; "\"false\""; "[]"; "{}" ] do
                            Expect.isError
                                (Config.parse ("""{"permissions":{"allow_unsandboxed":""" + invalid + "}}"))
                                invalid

                        Fixtures.withDirectorySync "galatea-command-scope-" (fun data ->
                            let state = ClientSettings.State(data, Config.parse "{}" |> ok)

                            let save (text: string) =
                                File.WriteAllText(Path.Combine(data, "config.json"), text)

                            save disabled
                            state.Reload() |> ok |> ignore

                            Expect.isFalse
                                state.Current.permissions.allowUnsandboxed
                                "live snapshot reflects the strict switch"

                            save "{}"
                            state.Reload() |> ok |> ignore

                            Expect.isTrue
                                state.Current.permissions.allowUnsandboxed
                                "removing the switch restores its default")

                    testCase "user hook lists default to empty and accept only the lifecycle fields"
                    <| fun () ->
                        Expect.equal (Config.parse "{}" |> ok).hooks HooksConfiguration.empty "default hooks"

                        let parsed =
                            Config.parse
                                """{"hooks":{"pre_tool_use":[{"matcher":"edit | write","command":"true","timeout_ms":1}],"post_tool_use":[{"command":"true"}],"stop":[{"command":"test","timeout_ms":300000}]}}"""
                            |> ok
                            |> _.hooks

                        Expect.equal
                            parsed.preToolUse
                            [
                                {
                                    matcher = Some "edit | write"
                                    command = "true"
                                    timeoutMs = 1
                                }
                            ]
                            "tool matcher and minimum timeout"

                        Expect.equal parsed.postToolUse.Head.timeoutMs 15_000 "omitted timeout"
                        Expect.equal parsed.stop.Head.timeoutMs 300_000 "maximum timeout"

                    testCase "invalid hook values fail strictly with the JSON path"
                    <| fun () ->
                        for event, hook, field in
                            [
                                "pre_tool_use", """{"command":" "}""", "command"
                                "pre_tool_use", """{"command":"script\u0000"}""", "command"
                                "post_tool_use", """{"command":"true","matcher":" "}""", "matcher"
                                "post_tool_use", """{"command":"true","timeout_ms":0}""", "timeout_ms"
                                "post_tool_use", """{"command":"true","timeout_ms":300001}""", "timeout_ms"
                                "post_tool_use", """{"command":"true","timeout_ms":1.5}""", "timeout_ms"
                                "stop", """{"command":"true","matcher":"*"}""", "matcher"
                                "pre_tool_use", """{"command":"true","shell":"/bin/bash"}""", "shell"
                            ] do
                            let raw = $"""{{"hooks":{{"%s{event}":[%s{hook}]}}}}"""

                            match Config.parse raw with
                            | Error reason -> Expect.stringStarts reason $"$.hooks.%s{event}[0].%s{field}" raw
                            | Ok _ -> failtestf "Accepted invalid hook %s." raw

                        Expect.equal
                            (Config.parse """{"hooks":{"before":[]}}""" |> Result.map ignore)
                            (Error "$.hooks.before is not a known field")
                            "unknown lifecycle name"

                    testCase "project configuration cannot declare hooks"
                    <| fun () ->
                        Fixtures.withDirectorySync "galatea-project-hooks-" (fun root ->
                            let project = Directory.CreateDirectory(Path.Combine(root, ".galatea")).FullName

                            File.WriteAllText(
                                Path.Combine(project, "config.json"),
                                """{"hooks":{"stop":[{"command":"true"}]}}"""
                            )

                            let data = Path.Combine(root, "data")

                            match Config.projectModel data root (Config.parse "{}" |> ok) with
                            | Error reason ->
                                Expect.stringContains reason "$.hooks is not a known field" "user config owns hooks"
                            | Ok _ -> failtest "project hooks were accepted")

                    testCase "configuration rejects removed fields as unknown"
                    <| fun () ->
                        for section, field in
                            [
                                "tools", "checks"
                                "tools", "result_window_ms"
                                "tools", "inline_result_bytes"
                                "tools", "host_approval"
                                "tools", "host_review"
                                "tools", "review"
                                "tools", "host_execution"
                                "tools", "approval"
                                "limits", "max_attempts"
                                "limits", "max_running_calls"
                                "limits", "operation_timeout_ms"
                                "model", "max_concurrent_turns"
                                "model", "capabilities"
                            ] do
                            let model =
                                if section = "model" then
                                    "{\"provider\":\"openai\","
                                else
                                    "{\"provider\":\"openai\",\"model\":\"fixture\"},\"" + section + "\":{"

                            match Config.parse ("{\"model\":" + model + "\"" + field + "\":1}}") with
                            | Error reason ->
                                // The whole `limits` section was removed, so it is unknown before its members are read.
                                let expected =
                                    if section = "limits" || section = "tools" then
                                        sprintf "$.%s is not a known field" section
                                    else
                                        sprintf "$.%s.%s is not a known field" section field

                                Expect.stringContains reason expected "removed fields are unknown"
                            | Ok _ -> failtestf "Removed field %s.%s was accepted." section field

                        for field in [ "inputs"; "compaction"; "sandbox"; "plugins"; "tools" ] do
                            match
                                Config.parse (
                                    "{\"model\":{\"provider\":\"openai\",\"model\":\"fixture\"},\""
                                    + field
                                    + "\":{}}"
                                )
                            with
                            | Error reason ->
                                Expect.stringContains
                                    reason
                                    (sprintf "$.%s is not a known field" field)
                                    "removed sections are unknown"
                            | Ok _ -> failtestf "Removed section %s was accepted." field
                    testCase "structural failures name the JSON path"
                    <| fun () ->
                        let failsWith expected raw =
                            Expect.equal (Config.parse raw |> Result.map ignore) (Error expected) raw

                        Expect.isNone (Config.parse "{}" |> ok).model "a missing model is valid"
                        failsWith "$.model.provider is required" """{"model":{}}"""

                        failsWith
                            "$.model.max_tokens has the wrong value type"
                            """{"model":{"provider":"openai","max_tokens":"8"}}"""

                        failsWith "$.mcp[1].prefix is required" """{"mcp":[{"prefix":"a","command":"c"},{}]}"""

                    testCase "semantic failures name the JSON path and the requirement"
                    <| fun () ->
                        let failsWith expected raw =
                            Expect.equal (Config.parse raw |> Result.map ignore) (Error expected) raw

                        failsWith
                            "$.providers.openai-compat.key_env must name an environment variable."
                            """{"providers":{"openai-compat":{"kind":"openai-compat","key_env":"A-B"}},"model":{"provider":"openai-compat","model":"m"}}"""

                        failsWith
                            "$.mcp[1].prefix must use 1 to 32 ASCII letters, digits, or underscores."
                            """{"mcp":[{"prefix":"a","command":"c"},{"prefix":"bad-name","command":"c"}]}"""

                        failsWith
                            "$.model.max_tokens must leave room for input within context_window."
                            """{"providers":{"openai":{"kind":"openai","key_env":"FIXTURE_KEY"}},"model":{"provider":"openai","model":"fixture","max_tokens":10,"context_window":10}}"""

                        failsWith "$.presets is not a known field" """{"presets":{"review":{"model":"fixture"}}}"""
                ]
        ]
