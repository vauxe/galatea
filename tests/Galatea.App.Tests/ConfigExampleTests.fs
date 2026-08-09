module Galatea.App.ConfigExampleTests

open System
open System.IO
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
            failtest "could not locate the repository root"
        else
            find directory.Parent

    find (DirectoryInfo AppContext.BaseDirectory)

let ``committed example is a complete production configuration`` () =
    let agentDirectory =
        Path.Combine(Path.GetTempPath(), "galatea-config-example-" + Guid.NewGuid().ToString "N")

    try
        Directory.CreateDirectory agentDirectory |> ignore

        File.Copy(
            Path.Combine(repositoryRoot (), "galatea.config.example.json"),
            Path.Combine(agentDirectory, "config.json")
        )

        let directory = AgentDirectory.select agentDirectory |> requireOk "agent directory"

        let config = AgentDirectory.loadConfig directory |> requireOk "example load"
        let host = HostConfig.parse config |> requireOk "example parse"

        Expect.equal host.model.kind ConfiguredProviderKind.Stub "the example selects the local stub"
        Expect.isTrue host.tools.state "the example publishes state tools"
        Expect.isTrue host.tools.skills "the example enables Agent Skills"
        Expect.isNone host.tools.local "the example grants no local execution"
        Expect.isNone host.tools.subagents "the example grants no scratch subagent"
        Expect.isEmpty host.tools.mcp "the example mounts no external server"
        Expect.equal host.limits HostConfig.defaults "the example uses the documented limits"

        Wiring.resolveConfiguration config
        |> requireOk "production configuration resolution"
        |> ignore
    finally
        if Directory.Exists agentDirectory then
            Directory.Delete(agentDirectory, true)

let ``configured arithmetic limits fail closed`` () =
    let parse (text: string) =
        let agentDirectory =
            Path.Combine(Path.GetTempPath(), "galatea-config-limit-" + Guid.NewGuid().ToString "N")

        try
            Directory.CreateDirectory agentDirectory |> ignore
            File.WriteAllText(Path.Combine(agentDirectory, "config.json"), text)

            let directory =
                AgentDirectory.select agentDirectory |> requireOk "limit agent directory"

            let config = AgentDirectory.loadConfig directory |> requireOk "limit config load"

            HostConfig.parse config
        finally
            if Directory.Exists agentDirectory then
                Directory.Delete(agentDirectory, true)

    let oversizedArray =
        """{"model":{"kind":"stub"},"limits":{"max_inline_bytes":2147483647}}"""

    let overflowingContextSum =
        """{"model":{"kind":"stub"},"limits":{"max_context_units":9223372036854775807,"available_context_units":9223372036854775806,"response_reserve_units":2,"context_recovery_reserve_units":1}}"""

    Expect.isError (parse oversizedArray) "an allocation limit must fit one runtime array"
    Expect.isError (parse overflowingContextSum) "context reserves must be checked without integer overflow"

let tests =
    testList
        "Galatea.App.ConfigExampleTests"
        [ testList
              "unit"
              [ testCase
                    "committed example is a complete production configuration"
                    ``committed example is a complete production configuration``
                testCase "configured arithmetic limits fail closed" ``configured arithmetic limits fail closed`` ] ]
