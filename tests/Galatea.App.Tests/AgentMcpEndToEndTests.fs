module Galatea.App.AgentMcpEndToEndTests

open System
open System.IO
open System.Text.Json
open Expecto
open Galatea.TestSupport
open Galatea.Core
open Galatea.Runtime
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

        match callTool tools (ToolName(prefix + "_" + toolName)) (ToolArgs args) with
        | Returned parts ->
            let text = Format.partsText parts.content
            Expect.isFalse (String.IsNullOrWhiteSpace text) "the agent returned content"
        | Refused refusal -> failtestf "agent refused: %s" (ToolOutcome.refusalText refusal)
        | Uncertain uncertainty -> failtestf "agent outcome was uncertain: %s" uncertainty.detail
    finally
        client.dispose ()

let private claudeServer () =
    let root = findRoot (DirectoryInfo AppContext.BaseDirectory)

    Path.Combine(root, "mcp", "Galatea.Mcp.ClaudeCode", "bin", "Debug", "net10.0", "Galatea.Mcp.ClaudeCode.dll")

let private mountClaude callTimeout =
    Mcp.mount
        (blobsIn ())
        "cc"
        (TimeSpan.FromSeconds 10.0)
        callTimeout
        (Mcp.stdioTransport (16 * 1024 * 1024) "dotnet" [ claudeServer () ])
    |> _.GetAwaiter().GetResult()

let private withFakeClaude
    (name: string)
    (script: string)
    (timeoutSeconds: string option)
    (callTimeout: TimeSpan)
    (body: ToolRuntime -> unit)
    =
    let fakeClaude = Path.Combine(tmpDir (), name)
    File.WriteAllText(fakeClaude, script)
    File.SetUnixFileMode(fakeClaude, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)

    let previousBin = Environment.GetEnvironmentVariable "GALATEA_CLAUDE_BIN"

    let previousTimeout =
        Environment.GetEnvironmentVariable "GALATEA_CLAUDE_TIMEOUT_SECONDS"

    Environment.SetEnvironmentVariable("GALATEA_CLAUDE_BIN", fakeClaude)

    timeoutSeconds
    |> Option.iter (fun value -> Environment.SetEnvironmentVariable("GALATEA_CLAUDE_TIMEOUT_SECONDS", value))

    try
        let entries, client = mountClaude callTimeout

        try
            body (entries |> Map.ofList |> ToolRegistry.create)
        finally
            client.dispose ()
    finally
        Environment.SetEnvironmentVariable("GALATEA_CLAUDE_BIN", previousBin)
        Environment.SetEnvironmentVariable("GALATEA_CLAUDE_TIMEOUT_SECONDS", previousTimeout)

let ``in-repo Claude Code MCP executable mounts without invoking Claude`` () =
    let server = claudeServer ()

    Expect.isTrue (File.Exists server) "build galatea.slnx before the integration test"

    let entries, client = mountClaude (TimeSpan.FromSeconds 10.0)

    try
        let names = entries |> List.map fst |> Set.ofList
        Expect.equal names (set [ "cc_claude"; "cc_claude_reply" ]) "the built executable publishes its exact catalog"

        let replySchema =
            entries
            |> Map.ofList
            |> ToolRegistry.create
            |> _.catalog.tools
            |> List.find (fun tool -> tool.tool = ToolName "cc_claude_reply")
            |> _.schema
            |> Option.defaultWith (fun () -> failtest "expected claude_reply schema")

        Expect.stringContains
            replySchema
            "\"required\":[\"session_id\",\"prompt\",\"cwd\"]"
            "a resumed Claude session requires the working directory returned by the initial call"
    finally
        client.dispose ()

let ``Claude Code MCP sends the prompt through stdin instead of argv`` () =
    let script =
        """#!/bin/sh
saw_prompt_arg=0
for arg in "$@"; do
  if [ "$arg" = "stdin-only-prompt" ]; then
    saw_prompt_arg=1
  fi
done
prompt=$(cat)
if [ "$prompt" = "stdin-only-prompt" ] && [ "$saw_prompt_arg" -eq 0 ]; then
  printf '%s\n' '{"type":"result","subtype":"success","result":"stdin-only-ok","session_id":"fake-session","is_error":false}'
else
  printf '%s\n' '{"type":"result","subtype":"error_during_execution","session_id":"fake-session","is_error":true,"errors":["stdin contract failed"]}'
fi
"""

    withFakeClaude "fake-claude" script None (TimeSpan.FromSeconds 10.0) (fun tools ->
        match callTool tools (ToolName "cc_claude") (ToolArgs """{"prompt":"stdin-only-prompt"}""") with
        | Returned parts ->
            Expect.stringContains
                (Format.partsText parts.content)
                "stdin-only-ok"
                "the fake CLI observed the prompt only on stdin"

            Expect.stringContains
                (Format.partsText parts.content)
                "cwd: "
                "the initial call returns the cwd needed to resume the project-scoped session"
        | outcome -> failtestf "the fake Claude call should return normally, got %A" outcome)

let ``Claude Code MCP rejects malformed structured CLI output`` () =
    let script =
        """#!/bin/sh
prompt=$(cat)
if [ "$prompt" != "shape" ]; then
  exit 2
fi
printf '%s\n' 'not-json'
"""

    withFakeClaude
        "fake-claude-malformed"
        script
        None
        (TimeSpan.FromSeconds 10.0)
        (fun tools ->
            match callTool tools (ToolName "cc_claude") (ToolArgs """{"prompt":"shape"}""") with
            | Returned parts ->
                let text = Format.partsText parts.content

                Expect.stringContains
                    text
                    "output-format json"
                    "malformed structured output is an attributed tool failure"

                Expect.isFalse (text = "not-json") "raw malformed stdout is never promoted to a successful answer"
            | outcome -> failtestf "the malformed CLI output should return an MCP tool error, got %A" outcome)

let ``Claude Code MCP enforces the official result discriminant and preserves retry coordinates on failure`` () =
    let script =
        """#!/bin/sh
prompt=$(cat)
case "$prompt" in
  missing-subtype)
    printf '%s\n' '{"type":"result","result":"must-not-pass","session_id":"shape-session","is_error":false}'
    ;;
  api-error-success)
    printf '%s\n' '{"type":"result","subtype":"success","result":"API request failed","session_id":"shape-session","is_error":true}'
    ;;
  *)
    printf '%s\n' '{"type":"result","subtype":"error_during_execution","session_id":"retry-session","is_error":true,"errors":["retryable failure"]}'
    ;;
esac
"""

    withFakeClaude "fake-claude-result-shapes" script None (TimeSpan.FromSeconds 10.0) (fun tools ->
        match callTool tools (ToolName "cc_claude") (ToolArgs "{\"prompt\":\"missing-subtype\"}") with
        | Returned parts ->
            let text = Format.partsText parts.content
            Expect.stringContains text "malformed" "a malformed discriminated result is an attributed failure"
            Expect.isFalse (text.Contains "must-not-pass") "malformed output never becomes an answer"
        | outcome -> failtestf "the malformed CLI result should be an MCP tool failure, got %A" outcome

        let cwd = tmpDir ()

        match
            callTool
                tools
                (ToolName "cc_claude")
                (ToolArgs(sprintf "{\"prompt\":\"api-error-success\",\"cwd\":%s}" (JsonSerializer.Serialize cwd)))
        with
        | Returned parts ->
            let text = Format.partsText parts.content
            Expect.stringContains text "API request failed" "success subtype may still report an API error"
            Expect.stringContains text "session_id: shape-session" "the API-error session remains resumable"
            Expect.stringContains text ("cwd: " + cwd) "the API-error result keeps its working directory"
        | outcome -> failtestf "the CLI API failure should remain an attributed tool result, got %A" outcome

        match
            callTool
                tools
                (ToolName "cc_claude")
                (ToolArgs(sprintf "{\"prompt\":\"failure\",\"cwd\":%s}" (JsonSerializer.Serialize cwd)))
        with
        | Returned parts ->
            let text = Format.partsText parts.content
            Expect.stringContains text "retryable failure" "the official error payload is surfaced"
            Expect.stringContains text "session_id: retry-session" "the failed session remains resumable"
            Expect.stringContains text ("cwd: " + cwd) "the failed session keeps its working directory"
        | outcome -> failtestf "the CLI failure should remain an attributed tool result, got %A" outcome)

let ``Claude Code MCP stops the subprocess immediately when captured output exceeds the boundary`` () =
    let script =
        """#!/bin/sh
head -c 17000000 /dev/zero | tr '\000' x
sleep 10
"""

    withFakeClaude "fake-claude-overflow" script (Some "5") (TimeSpan.FromSeconds 12.0) (fun tools ->
        let elapsed = Diagnostics.Stopwatch.StartNew()

        match callTool tools (ToolName "cc_claude") (ToolArgs """{"prompt":"overflow"}""") with
        | Returned parts ->
            elapsed.Stop()
            Expect.stringContains (Format.partsText parts.content) "exceeds" "the byte boundary is explicit"

            Expect.isLessThan
                elapsed.Elapsed
                (TimeSpan.FromSeconds 3.0)
                "overflow kills and joins the subprocess instead of draining until its total timeout"
        | outcome -> failtestf "the overflow should remain an attributed tool failure, got %A" outcome)

let ``in-repo Claude MCP server reports JSON-RPC errors and enforces initialization`` () =
    let server = claudeServer ()

    let start =
        Diagnostics.ProcessStartInfo(
            "dotnet",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        )

    start.ArgumentList.Add server
    use child = new Diagnostics.Process(StartInfo = start)
    child.Start() |> ignore

    let exchange (line: string) =
        child.StandardInput.WriteLine line
        child.StandardInput.Flush()

        let response =
            child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds 2.0).Result

        JsonDocument.Parse response

    try
        use parseError = exchange "{"
        Expect.equal (parseError.RootElement.GetProperty("error").GetProperty("code").GetInt32()) -32700 "parse error"
        Expect.equal (parseError.RootElement.GetProperty("id").ValueKind) JsonValueKind.Null "the unknown id is null"

        use preInit =
            exchange """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}"""

        Expect.equal
            (preInit.RootElement.GetProperty("error").GetProperty("code").GetInt32())
            -32600
            "operational requests require initialization"

        use invalidInitialize =
            exchange """{"jsonrpc":"2.0","id":2,"method":"initialize","params":{"protocolVersion":"unsupported"}}"""

        Expect.equal
            (invalidInitialize.RootElement.GetProperty("error").GetProperty("code").GetInt32())
            -32602
            "initialize requires the official capabilities and clientInfo objects"

        use initialized =
            exchange
                """{"jsonrpc":"2.0","id":3,"method":"initialize","params":{"protocolVersion":"unsupported","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}"""

        Expect.equal
            (initialized.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString())
            "2025-11-25"
            "the server selects its supported protocol instead of echoing an arbitrary version"

        use preRunningPing =
            exchange """{"jsonrpc":"2.0","id":4,"method":"ping","params":{}}"""

        Expect.equal (preRunningPing.RootElement.GetProperty("result").GetRawText()) "{}" "base ping remains available"

        child.StandardInput.WriteLine """{"jsonrpc":"2.0","method":"notifications/initialized","params":[]}"""
        child.StandardInput.Flush()

        use stillAwaiting =
            exchange """{"jsonrpc":"2.0","id":5,"method":"tools/list","params":{}}"""

        Expect.equal
            (stillAwaiting.RootElement.GetProperty("error").GetProperty("code").GetInt32())
            -32600
            "a malformed initialized notification cannot advance lifecycle"

        child.StandardInput.WriteLine """{"jsonrpc":"2.0","method":"notifications/initialized","params":{}}"""
        child.StandardInput.Flush()

        use tools =
            exchange """{"jsonrpc":"2.0","id":6,"method":"tools/list","params":{}}"""

        Expect.equal (tools.RootElement.GetProperty("result").GetProperty("tools").GetArrayLength()) 2 "running catalog"

        use fractional =
            exchange """{"jsonrpc":"2.0","id":1.5,"method":"ping","params":{}}"""

        Expect.equal
            (fractional.RootElement.GetProperty("id").ValueKind)
            JsonValueKind.Null
            "fractional ids are invalid"

        child.StandardInput.WriteLine """{"jsonrpc":"2.0","id":99,"result":{}}"""
        child.StandardInput.Flush()

        use afterResponse =
            exchange """{"jsonrpc":"2.0","id":7,"method":"ping","params":{}}"""

        Expect.equal (afterResponse.RootElement.GetProperty("id").GetInt32()) 7 "a Response receives no response"

        use emptyMethod = exchange """{"jsonrpc":"2.0","id":8,"method":"","params":{}}"""

        Expect.equal
            (emptyMethod.RootElement.GetProperty("error").GetProperty("code").GetInt32())
            -32601
            "an unknown string method is method-not-found"
    finally
        try
            child.Kill true
        with _ ->
            ()

let ``LIVE opt-in Claude Code MCP answers through the real subprocess boundary`` () =
    requireOptIn ()
    let server = claudeServer ()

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
                    ``in-repo Claude Code MCP executable mounts without invoking Claude``
                unixCase
                    "Claude Code MCP sends the prompt through stdin instead of argv"
                    ``Claude Code MCP sends the prompt through stdin instead of argv``
                unixCase
                    "Claude Code MCP rejects malformed structured CLI output"
                    ``Claude Code MCP rejects malformed structured CLI output``
                unixCase
                    "Claude Code MCP enforces the official result discriminant and preserves retry coordinates on failure"
                    ``Claude Code MCP enforces the official result discriminant and preserves retry coordinates on failure``
                unixCase
                    "Claude Code MCP stops the subprocess immediately when captured output exceeds the boundary"
                    ``Claude Code MCP stops the subprocess immediately when captured output exceeds the boundary``
                testCase
                    "in-repo Claude MCP server reports JSON-RPC errors and enforces initialization"
                    ``in-repo Claude MCP server reports JSON-RPC errors and enforces initialization`` ]
          testList
              "live"
              [ testCase
                    "LIVE opt-in Claude Code MCP answers through the real subprocess boundary"
                    ``LIVE opt-in Claude Code MCP answers through the real subprocess boundary``
                testCase
                    "LIVE opt-in Codex MCP answers through the real subprocess boundary"
                    ``LIVE opt-in Codex MCP answers through the real subprocess boundary`` ] ]
