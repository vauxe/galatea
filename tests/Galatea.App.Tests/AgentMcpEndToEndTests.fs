module Galatea.App.AgentMcpEndToEndTests

open System
open System.IO
open Expecto
open Galatea.Core
open Galatea.App
open Galatea.App.UnitTestSupport

let rec private findRoot (directory: DirectoryInfo) =
    if File.Exists(Path.Combine(directory.FullName, "galatea.slnx")) then
        directory.FullName
    elif isNull directory.Parent then
        failwith "repository root not found"
    else
        findRoot directory.Parent

let private requireOptIn () =
    if Environment.GetEnvironmentVariable "GALATEA_E2E_AGENTS" <> "1" then
        skiptest "set GALATEA_E2E_AGENTS=1 with the agent CLI installed and authenticated"

let private callMounted prefix toolName transport args =
    let entries, client =
        Mcp.mount (blobsIn ()) prefix (TimeSpan.FromSeconds 30.0) (TimeSpan.FromMinutes 4.0) transport
        |> _.GetAwaiter().GetResult()

    try
        let tools = entries |> Map.ofList |> ToolRegistry.create

        match callTool tools (ToolName(prefix + "." + toolName)) (ToolArgs args) with
        | Returned parts ->
            let text = Format.partsText parts.content
            Expect.isFalse (String.IsNullOrWhiteSpace text) "the agent returned content"
        | Refused refusal -> failtestf "agent refused: %s" (ToolOutcome.refusalText refusal)
        | Uncertain uncertainty -> failtestf "agent outcome was uncertain: %s" uncertainty.detail
    finally
        client.dispose ()

let ``in-repo Claude Code MCP executable mounts without invoking Claude`` () =
    let root = findRoot (DirectoryInfo AppContext.BaseDirectory)

    let server =
        Path.Combine(root, "mcp", "Galatea.Mcp.ClaudeCode", "bin", "Debug", "net10.0", "Galatea.Mcp.ClaudeCode.dll")

    Expect.isTrue (File.Exists server) "build galatea.slnx before the integration test"

    let entries, client =
        Mcp.mount
            (blobsIn ())
            "cc"
            (TimeSpan.FromSeconds 10.0)
            (TimeSpan.FromSeconds 10.0)
            (Mcp.stdioTransport (16 * 1024 * 1024) "dotnet" [ server ])
        |> _.GetAwaiter().GetResult()

    try
        let names = entries |> List.map fst |> Set.ofList
        Expect.equal names (set [ "cc.claude"; "cc.claude_reply" ]) "the built executable publishes its exact catalog"
    finally
        client.dispose ()

let ``LIVE opt-in Claude Code MCP answers through the real subprocess boundary`` () =
    requireOptIn ()
    let root = findRoot (DirectoryInfo AppContext.BaseDirectory)

    let server =
        Path.Combine(root, "mcp", "Galatea.Mcp.ClaudeCode", "bin", "Debug", "net10.0", "Galatea.Mcp.ClaudeCode.dll")

    Expect.isTrue (File.Exists server) "build galatea.slnx before the live MCP test"

    callMounted
        "cc"
        "claude"
        (Mcp.stdioTransport (16 * 1024 * 1024) "dotnet" [ server ])
        "{\"prompt\":\"Reply with exactly HELLO\",\"cwd\":\"/tmp\"}"

let ``LIVE opt-in Codex MCP answers through the real subprocess boundary`` () =
    requireOptIn ()

    callMounted
        "cx"
        "codex"
        (Mcp.stdioTransport (16 * 1024 * 1024) "codex" [ "mcp-server" ])
        "{\"prompt\":\"Reply with exactly HELLO\",\"approval-policy\":\"never\",\"cwd\":\"/tmp\"}"

let tests =
    testList
        "Galatea.App.AgentMcpEndToEndTests"
        [ testList
              "integration"
              [ testCase
                    "in-repo Claude Code MCP executable mounts without invoking Claude"
                    ``in-repo Claude Code MCP executable mounts without invoking Claude`` ]
          testList
              "live"
              [ testCase
                    "LIVE opt-in Claude Code MCP answers through the real subprocess boundary"
                    ``LIVE opt-in Claude Code MCP answers through the real subprocess boundary``
                testCase
                    "LIVE opt-in Codex MCP answers through the real subprocess boundary"
                    ``LIVE opt-in Codex MCP answers through the real subprocess boundary`` ] ]
