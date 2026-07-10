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
    match
        Mcp.mount (blobsIn ()) prefix (TimeSpan.FromSeconds 30.0) (TimeSpan.FromMinutes 4.0) transport
        |> _.GetAwaiter().GetResult()
    with
    | None -> failtestf "%s MCP server did not complete its handshake" prefix
    | Some(entries, client) ->
        try
            let _, handler =
                entries
                |> List.pick (fun (name, entry) -> if name = prefix + "." + toolName then Some entry else None)

            match handler (ToolArgs args) |> _.GetAwaiter().GetResult() with
            | Returned parts ->
                let text = Format.partsText parts
                Expect.isFalse (String.IsNullOrWhiteSpace text) "the agent returned content"
            | Refused refusal -> failtestf "agent refused: %s" (ToolOutcome.refusalText refusal)
            | Uncertain uncertainty -> failtestf "agent outcome was uncertain: %s" uncertainty.detail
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
        (Mcp.stdioTransport "dotnet" [ server ])
        "{\"prompt\":\"Reply with exactly HELLO\",\"cwd\":\"/tmp\"}"

let ``LIVE opt-in Codex MCP answers through the real subprocess boundary`` () =
    requireOptIn ()

    callMounted
        "cx"
        "codex"
        (Mcp.stdioTransport "codex" [ "mcp-server" ])
        "{\"prompt\":\"Reply with exactly HELLO\",\"approval-policy\":\"never\",\"cwd\":\"/tmp\"}"

let tests =
    testList
        "Galatea.App.AgentMcpEndToEndTests"
        [ testList
              "live"
              [ testCase
                    "LIVE opt-in Claude Code MCP answers through the real subprocess boundary"
                    ``LIVE opt-in Claude Code MCP answers through the real subprocess boundary``
                testCase
                    "LIVE opt-in Codex MCP answers through the real subprocess boundary"
                    ``LIVE opt-in Codex MCP answers through the real subprocess boundary`` ] ]
