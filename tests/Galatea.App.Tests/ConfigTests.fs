module Galatea.App.ConfigTests

open System
open System.IO
open System.Text.Json
open Expecto
open Galatea.App

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private repositoryRoot () =
    let rec find (directory: DirectoryInfo) =
        if File.Exists(Path.Combine(directory.FullName, "galatea.slnx")) then
            directory.FullName
        elif isNull directory.Parent then
            failtest "repository root was not found"
        else
            find directory.Parent

    find (DirectoryInfo AppContext.BaseDirectory)

let private parse (text: string) =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-config-test-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory directory |> ignore

    try
        File.WriteAllText(Path.Combine(directory, "config.json"), text)
        let selected = AgentDirectory.select directory |> requireOk "directory"
        AgentDirectory.loadConfig selected |> requireOk "load" |> HostConfig.parse
    finally
        Directory.Delete(directory, true)

let ``committed example uses the complete default host`` () =
    let text =
        File.ReadAllText(Path.Combine(repositoryRoot (), "galatea.config.example.json"))

    let host = parse text |> requireOk "example"

    Expect.equal host.model.kind ConfiguredProviderKind.Stub "the example is offline"
    Expect.isTrue host.tools.skills "skills are part of the default host"
    Expect.isEmpty host.tools.mcp "the example starts without external tools"
    Expect.isEmpty host.peers "the example starts without peer bindings"
    Expect.equal host.limits HostConfig.defaults "all omitted limits have one default source"

let ``configuration rejects unknown fields and invalid limits`` () =
    Expect.isError (parse """{"model":{"kind":"stub"},"extra":true}""") "the root is strict"

    Expect.isError
        (parse """{"model":{"kind":"stub"},"limits":{"max_input_bytes":65537,"max_inline_bytes":65536}}""")
        "input cannot exceed retained inline content"

    Expect.isError
        (parse """{"model":{"kind":"stub"},"limits":{"max_active_operations":2,"max_reminders":3}}""")
        "reminders consume active-operation capacity"

    let tiny =
        parse """{"model":{"kind":"stub"},"limits":{"max_input_bytes":1,"max_inline_bytes":1}}"""
        |> requireOk "tiny limits"

    Expect.isError (LimitWiring.resolveLimits tiny.limits) "runtime prompts fit the retained inline-content bound"

let ``MCP prefixes are unique`` () =
    let mount =
        """{"prefix":"same","discovery_timeout_ms":1000,"call_timeout_ms":1000,"transport":{"kind":"http","url":"https://example.test/mcp","max_response_bytes":4096}}"""

    Expect.isError
        (parse (
            "{\"model\":{\"kind\":\"stub\"},\"tools\":{\"mcp\":["
            + mount
            + ","
            + mount
            + "]}}"
        ))
        "two mounts cannot publish through the same prefix"

let ``skills can be disabled explicitly`` () =
    let host =
        parse """{"model":{"kind":"stub"},"tools":{"skills":false}}"""
        |> requireOk "skills configuration"

    Expect.isFalse host.tools.skills "the host controls skill publication"

let ``subagents have one isolated host boundary`` () =
    let working = Path.GetTempPath() |> Path.GetFullPath

    let host =
        parse (
            "{\"model\":{\"kind\":\"stub\"},\"tools\":{\"subagents\":{\"environment\":\"Review only explicit material.\",\"working_directory\":"
            + JsonSerializer.Serialize working
            + ",\"tools\":[\"open\"]}}}"
        )
        |> requireOk "subagent configuration"

    let configured =
        host.tools.subagents
        |> Option.defaultWith (fun () -> failtest "subagents were not configured")

    Expect.equal configured.workingDirectory working "the child directory is host-selected"
    Expect.equal configured.tools [ "open" ] "the child tool ceiling is explicit"

let ``local tools require one explicit absolute authority root`` () =
    let root = Path.GetTempPath() |> Path.GetFullPath
    let quotedRoot = JsonSerializer.Serialize root

    let host =
        parse (
            "{\"model\":{\"kind\":\"stub\"},\"tools\":{\"local\":{\"root\":"
            + quotedRoot
            + ",\"exclude\":[],\"files\":true}}}"
        )
        |> requireOk "local configuration"

    let local =
        host.tools.local
        |> Option.defaultWith (fun () -> failtest "local tools were not configured")

    Expect.equal local.root root "the authority root is normalized"
    Expect.isEmpty local.excluded "the exclusion list is exact"
    Expect.isTrue local.files "file tools are enabled explicitly"
    Expect.isNone local.shell "the shell is absent until configured"

    let shellHost =
        parse (
            "{\"model\":{\"kind\":\"stub\"},\"tools\":{\"local\":{\"root\":"
            + quotedRoot
            + ",\"files\":false,\"shell\":{\"program\":\"/bin/sh\",\"arguments\":[\"-c\"]}}}}"
        )
        |> requireOk "shell configuration"

    let shell =
        shellHost.tools.local
        |> Option.bind _.shell
        |> Option.defaultWith (fun () -> failtest "shell was not configured")

    Expect.equal shell.program "/bin/sh" "the interpreter path is exact"
    Expect.equal shell.arguments [ "-c" ] "interpreter arguments retain order"

    Expect.isError
        (parse """{"model":{"kind":"stub"},"tools":{"local":{"root":"relative","exclude":[],"files":true}}}""")
        "relative authority is ambiguous"

let ``peer aliases bind exact agent directories`` () =
    let directory = Path.GetTempPath() |> Path.GetFullPath

    let host =
        parse (
            "{\"model\":{\"kind\":\"stub\"},\"peers\":{\"reviewer\":{\"agent\":"
            + JsonSerializer.Serialize directory
            + "}}}"
        )
        |> requireOk "peer configuration"

    Expect.equal
        host.peers
        [ { name = "reviewer"
            agentDirectory = directory } ]
        "the alias cannot select a path at call time"

    Expect.isError
        (parse (
            "{\"model\":{\"kind\":\"stub\"},\"peers\":{\"bad peer\":{\"agent\":"
            + JsonSerializer.Serialize directory
            + "}}}"
        ))
        "peer names must be safe model-facing identifiers"

let tests =
    testList
        "Galatea.App.ConfigTests"
        [ testList
              "unit"
              [ testCase
                    "committed example uses the complete default host"
                    ``committed example uses the complete default host``
                testCase
                    "configuration rejects unknown fields and invalid limits"
                    ``configuration rejects unknown fields and invalid limits``
                testCase "MCP prefixes are unique" ``MCP prefixes are unique``
                testCase "skills can be disabled explicitly" ``skills can be disabled explicitly``
                testCase "subagents have one isolated host boundary" ``subagents have one isolated host boundary``
                testCase
                    "local tools require one explicit absolute authority root"
                    ``local tools require one explicit absolute authority root``
                testCase "peer aliases bind exact agent directories" ``peer aliases bind exact agent directories`` ] ]
