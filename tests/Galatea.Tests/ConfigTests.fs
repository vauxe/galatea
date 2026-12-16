module Galatea.Tests.ConfigTests

open System
open System.IO
open Expecto
open Galatea.Engine
open Galatea.Tests.EngineFixture

let private defaults = Config.parseConfig "{}"B |> ok

let tests =
    testList
        "config"
        [
            testList
                "unit.config"
                [
                    test "autonomy restriction keeps the stricter mode for every parent and child" {
                        let full, auto, ask = Autonomy.Full, Autonomy.Auto, Autonomy.Ask

                        for parent, expected in
                            [ full, [ full; auto; ask ]; auto, [ auto; auto; ask ]; ask, [ ask; ask; ask ] ] do
                            Expect.equal
                                (List.map (Autonomy.restrict parent) [ full; auto; ask ])
                                expected
                                (string parent)
                    }

                    test "only key_file selects a provider key file" {
                        let config =
                            Config.parseConfig """{"providers":[{"name":"test","kind":"openai","keyFile":"old"}]}"""B
                            |> ok

                        Expect.isNone config.providers.Head.keyFile "camel case ignored"
                    }

                    test "round trips all providers, model, hooks, limits and MCP transports" {
                        let provider kind =
                            {
                                name = string kind
                                kind = kind
                                baseUrl = Some "https://localhost/"
                                keyFile = Some "keys/key"
                                apiKeyEnv = None
                                apiKey = None
                                authFile = Some "auth"
                            }

                        let hook =
                            {
                                command = "check"
                                args = [ "a"; "b\n" ]
                                matcher = Some "edit"
                            }

                        for autonomy in [ Autonomy.Ask; Autonomy.Full; Autonomy.Auto ] do
                            let config =
                                {
                                    providers =
                                        [
                                            ProviderKind.Anthropic
                                            ProviderKind.OpenAI
                                            ProviderKind.ChatGpt
                                            ProviderKind.OpenAICompat
                                            ProviderKind.Gemini
                                        ]
                                        |> List.map provider
                                    models =
                                        [
                                            {
                                                name = "main"
                                                provider = "ChatGpt"
                                                model = "m"
                                            }
                                        ]
                                    defaultModel = Some "main"
                                    reviewModel = Some "review"
                                    autonomy = autonomy
                                    safeCommands = [ "git status" ]
                                    webFetchAllowlist = [ "example.org" ]
                                    preToolUseHooks = [ hook ]
                                    postToolUseHooks = [ { hook with matcher = None } ]
                                    mcpServers =
                                        [
                                            {
                                                name = "local"
                                                transport = McpTransport.Stdio("runner", [ "--local" ])
                                                readOnly = true
                                            }
                                            {
                                                name = "remote"
                                                transport = McpTransport.Http "https://localhost"
                                                readOnly = false
                                            }
                                        ]
                                    maxSteps = 53
                                    compactAtTokens = 45500L
                                    budgetTokens = Some 9000000000L
                                    maxConcurrentInfer = 7
                                    reviewConcurrency = 3
                                }

                            Expect.equal (Config.serializeConfig config |> Config.parseConfig) (Ok config) "round trip"

                        Expect.equal defaults.autonomy Autonomy.Auto "default autonomy"
                        Expect.equal defaults.maxConcurrentInfer 64 "inference slots"
                        Expect.equal defaults.reviewConcurrency 16 "review slots"
                    }
                    test "MCP server names are unique and cannot contain the tool delimiter" {
                        let parse names =
                            let servers =
                                names
                                |> List.map (fun name ->
                                    {
                                        name = name
                                        transport = McpTransport.Stdio("test", [])
                                        readOnly = false
                                    })

                            Config.serializeConfig { defaults with mcpServers = servers }
                            |> Config.parseConfig

                        for name in [ ""; " "; "foo.bar"; "a__b"; "a_"; "é"; "a" ] do
                            Expect.isError (parse [ "a"; name ]) $"invalid or duplicate name '{name}'"

                        Expect.isOk (parse [ "a"; "a_b-2"; "_A" ]) "unambiguous names"
                    }
                    test "malformed or ambiguous settings fail" {
                        for raw in
                            [
                                "[]"
                                "{"
                                """{"autonomy":"invalid"}"""
                                """{"maxSteps":0}"""
                                """{"reviewConcurrency":2147483648}"""
                                """{"autonomy":"auto","autonomy":"full"}"""
                                """{"safeCommands":{}}"""
                                """{"providers":[{"name":null,"kind":"openai"}]}"""
                                """{"mcpServers":[{"transport":"bad"}]}"""
                            ] do
                            Expect.isError (Config.parseConfig (bytes raw)) raw
                    }
                    test "only safe dev keys and locales survive" {
                        let keep =
                            [
                                "TERM"
                                "COLORTERM"
                                "PATH"
                                "HOME"
                                "USER"
                                "LOGNAME"
                                "SHELL"
                                "NO_COLOR"
                                "FORCE_COLOR"
                                "LANG"
                                "TZ"
                                "TMPDIR"
                                "LC_ALL"
                                "LC_CTYPE"
                                "LC_NUMERIC"
                                "LC_TIME"
                                "LC_COLLATE"
                                "LC_MONETARY"
                                "LC_MESSAGES"
                                "LC_PAPER"
                                "LC_NAME"
                                "LC_ADDRESS"
                                "LC_TELEPHONE"
                                "LC_MEASUREMENT"
                                "LC_IDENTIFICATION"
                                "VIRTUAL_ENV"
                                "DOTNET_ROOT"
                                "DOTNET_CLI_HOME"
                                "DOTNET_CLI_TELEMETRY_OPTOUT"
                                "CARGO_HOME"
                                "RUSTUP_HOME"
                                "GOPATH"
                                "GOROOT"
                                "PYENV_ROOT"
                                "NVM_DIR"
                                "XDG_CONFIG_HOME"
                                "XDG_CACHE_HOME"
                                "XDG_DATA_HOME"
                                "XDG_STATE_HOME"
                                "XDG_RUNTIME_DIR"
                            ]

                        let drop =
                            [
                                "LD_PRELOAD"
                                "DYLD_INSERT_LIBRARIES"
                                "LD_LIBRARY_PATH"
                                "BASH_ENV"
                                "ENV"
                                "ZDOTDIR"
                                "NODE_OPTIONS"
                                "PYTHONPATH"
                                "RUBYOPT"
                                "PERL5OPT"
                                "GIT_SSH_COMMAND"
                                "GIT_EXEC_PATH"
                                "GIT_ASKPASS"
                                "SSH_ASKPASS"
                                "PROMPT_COMMAND"
                                "OPENAI_API_KEY"
                                "ANTHROPIC_API_KEY"
                                "GEMINI_API_KEY"
                                "AWS_ACCESS_KEY_ID"
                                "AZURE_SECRET"
                                "GH_TOKEN"
                                "GITHUB_TOKEN"
                                "GALATEA_SERVER_TOKEN"
                                "MCP_SECRET"
                                "LC_API_KEY"
                                "LC_KEY"
                                "LC_AUTH"
                                "LC_BEARER"
                                "LC_TEST_SECRET_VALUE"
                                "LC_CUSTOM_TOKEN"
                                "OTHER"
                            ]

                        let env names =
                            names |> List.map (fun n -> n, "v") |> Map.ofList

                        Expect.equal (Config.filterLaunchEnv (env (keep @ drop))) (env keep) "allowlist"
                    }
                ]
            testList
                "integration.config"
                [
                    test "optional null config values use the same defaults as absent fields" {
                        use tmp = new TempDir()

                        let path =
                            tmp.Write
                                "config.json"
                                """{"defaultModel":null,"reviewModel":null,"autonomy":null,"maxSteps":null,
                                "budgetTokens":null,"safeCommands":null,
                                "providers":[{"name":"p","kind":"openai","baseUrl":null,"key_file":null,"auth_file":null}],
                                "mcpServers":[{"name":"s","transport":"stdio","command":"cmd","read_only":null}]}"""

                        File.SetUnixFileMode(path, enum<UnixFileMode> 0o600)

                        let expected =
                            """{"providers":[{"name":"p","kind":"openai"}],
                                "mcpServers":[{"name":"s","transport":"stdio","command":"cmd"}]}"""
                            |> bytes
                            |> Config.parseConfig
                            |> ok

                        Expect.equal (Config.loadConfig tmp.Root) (Ok expected) "null options"
                    }
                    testCaseTask "configuration rejects symlinks and FIFOs"
                    <| fun () ->
                        task {
                            use tmp = new TempDir()
                            let path = tmp.Path "config.json"
                            File.CreateSymbolicLink(path, tmp.Write "real" "{}") |> ignore
                            Expect.isError (Config.loadConfig tmp.Root) "linked config"
                            File.Delete path
                            do! rejectsFifo path (fun () -> Config.loadConfig tmp.Root)
                        }
                    testSequenced
                    <| test "GALATEA_HOME resolves aliases and is omitted from child environment" {
                        use tmp = new TempDir()
                        let old = Environment.GetEnvironmentVariable "GALATEA_HOME"

                        try
                            let path = tmp.Dir "home"
                            Directory.CreateSymbolicLink(tmp.Path "link", path) |> ignore
                            Environment.SetEnvironmentVariable("GALATEA_HOME", tmp.Path "link/new")
                            Expect.equal (Config.galateaHome ()) (tmp.Path "home/new") "canonical"
                            Expect.isFalse ((Config.currentLaunchEnv ()).ContainsKey "GALATEA_HOME") "home omitted"
                        finally
                            Environment.SetEnvironmentVariable("GALATEA_HOME", old)
                    }
                    test "config accepts user-owned readable files but rejects group and other writes" {
                        use tmp = new TempDir()
                        let path = tmp.Write "config.json" "{}"
                        File.SetUnixFileMode(path, enum<UnixFileMode> 0o644)
                        Expect.equal (Config.loadConfig tmp.Root) (Ok defaults) "readable"

                        for mode in [ 0o620; 0o602 ] do
                            File.SetUnixFileMode(path, enum<UnixFileMode> mode)
                            Expect.isError (Config.loadConfig tmp.Root) "untrusted writer"
                    }
                    test "atomic private save leaves old descriptor intact" {
                        use tmp = new TempDir()
                        let home = tmp.Path "private"
                        Expect.equal (Config.loadConfig home) (Ok defaults) "missing config"
                        Config.saveConfigAtomic home defaults
                        let path = tmp.Path "private/config.json"
                        use old = File.OpenRead path

                        let newConfig =
                            { defaults with
                                autonomy = Autonomy.Ask
                            }

                        Config.saveConfigAtomic home newConfig
                        let raw = Array.zeroCreate<byte>(int old.Length)
                        old.ReadExactly raw
                        Expect.equal (Config.parseConfig raw) (Ok defaults) "old inode"
                        Expect.equal (Config.loadConfig home) (Ok newConfig) "fresh snapshot"
                        Expect.equal (mode home, mode path) (0o700, 0o600) "private"
                        Expect.equal (Directory.GetFiles home) [| path |] "no staging files"
                    }
                ]
        ]
