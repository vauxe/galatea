module Galatea.App.AgentMcpEndToEndTests

open Expecto
open Galatea.TestSupport

open System
open System.IO
open System.Threading.Tasks
open System.Threading.Channels
open Galatea.Core
open Galatea.Runtime
open Galatea.App
open Galatea.App.RuntimeEndToEndSupport


let ``MCP: the real client mounts the Claude Code server subprocess and round-trips claude / failure / claude_reply``
    ()
    =
    match mountClaude (Some(fakeClaude.Force())) 120.0 with
    | None -> skiptest "mcp/Galatea.Mcp.ClaudeCode not built — build the full slnx"
    | Some(entries, client) ->
        try
            let names = toolNames entries

            Expect.contains
                names
                (ToolName "cc.claude")
                "the claude tool should be listed (namespaced under the mount prefix)"

            Expect.contains names (ToolName "cc.claude_reply") "the claude_reply tool should be listed"
            // the server-advertised inputSchema flows through the real client into the catalog (not discarded → not accept-any)
            let claudeSchema =
                entries
                |> List.pick (fun (n, (s, _)) -> if n = "cc.claude" then Some s.schema else None)

            Expect.isSome claudeSchema "the MCP server's advertised inputSchema is captured onto the tool"

            Expect.stringContains
                (Option.defaultValue "" claudeSchema)
                "prompt"
                "the captured schema carries the server's declared parameter"

            Expect.stringContains
                (Option.defaultValue "" claudeSchema)
                "required"
                "and its required-fields constraint (proving it is the real schema, not accept-any)"
            // success: the prompt reaches claude over the real wire and its answer + a session id come back
            let ok = callText entries "cc.claude" "{\"prompt\":\"hello\"}"
            Expect.stringContains ok "echo:hello" "the prompt should round-trip to claude and its answer return"
            Expect.stringContains ok "session_id:" "a session id should come back for resuming"
            // failure: the CLI's is_error is surfaced as an honest attributed outcome (never a fabricated success)
            let bad = callText entries "cc.claude" "{\"prompt\":\"FAIL\"}"
            Expect.stringContains bad "claude failed" "a claude failure must surface honestly, not as success"
            Expect.stringContains bad "session_id: S-FAIL" "the session id is kept recoverable even on failure"
            // resume: the session id threads through to --resume
            let resumed =
                callText entries "cc.claude_reply" "{\"session_id\":\"S-7\",\"prompt\":\"again\"}"

            Expect.stringContains resumed "echo:again (resumed)" "claude_reply should resume the named session"
            Expect.stringContains resumed "session_id: S-7" "the resumed session id should be echoed back"
        finally
            client.dispose ()
            clearClaudeEnv ()

let ``LIVE (opt-in): the real Claude Code agent answers, resumes a session (multi-message), and fails honestly`` () =
    if not (agentsOptIn ()) then
        skiptest "LIVE agents e2e — set GALATEA_E2E_AGENTS=1 (claude on PATH + logged in)"
    else
        match mountClaude None 240.0 with // real claude; client waits 240s, server bound ~180s → never evicts
        | None -> skiptest "mcp/Galatea.Mcp.ClaudeCode not built — build the full slnx"
        | Some(entries, client) ->
            try
                // one-shot: start a fresh session and have it hold a fact
                let first =
                    callText
                        entries
                        "cc.claude"
                        "{\"prompt\":\"Remember the word BANANA for later. Reply with exactly: OK\"}"

                Expect.isFalse (first.Contains "claude failed") "claude should answer, not fail"
                let sid = rx "session_id:\\s*([0-9a-fA-F-]+)" first
                Expect.isSome sid "a session id should come back from the first call"
                // multi-message: resume the SAME session — it must remember BANANA
                let second =
                    callText
                        entries
                        "cc.claude_reply"
                        (sprintf
                            "{\"session_id\":\"%s\",\"prompt\":\"What word did I ask you to remember? Reply with exactly that word, nothing else.\"}"
                            sid.Value)

                Expect.stringContains
                    second
                    "BANANA"
                    "claude_reply must continue the SAME conversation (remember BANANA)"
                // failure scenario: resuming a nonexistent session is surfaced honestly, never a fabricated success
                let bad =
                    callText
                        entries
                        "cc.claude_reply"
                        "{\"session_id\":\"00000000-0000-0000-0000-000000000000\",\"prompt\":\"hi\"}"

                Expect.stringContains
                    bad
                    "claude failed"
                    "resuming a nonexistent session must surface an honest failure"
            finally
                client.dispose ()
                clearClaudeEnv ()

let ``LIVE (opt-in): the real Codex agent answers and continues a thread (multi-message)`` () =
    if not (agentsOptIn ()) then
        skiptest "LIVE agents e2e — set GALATEA_E2E_AGENTS=1 (codex on PATH + logged in)"
    else
        match mountCodex 240.0 with
        | None -> skiptest "codex not installed / mcp-server handshake failed"
        | Some(entries, client) ->
            try
                let names = toolNames entries |> List.map (fun (ToolName n) -> n)
                Expect.contains names "cx.codex" "the codex tool should be listed"
                // derive the continuation tool name (codex-reply vs codex_reply varies by codex version) rather than hardcoding
                let replyTool =
                    names |> List.tryFind (fun n -> n <> "cx.codex" && n.Contains "reply")

                Expect.isSome replyTool "a codex reply/continue tool should be listed"
                // one-shot: start a session; the threadId comes back in structuredContent (surfaced by the client)
                let first =
                    callText
                        entries
                        "cx.codex"
                        "{\"prompt\":\"Remember the word BANANA for later. Reply with exactly: OK\",\"approval-policy\":\"never\",\"cwd\":\"/tmp\"}"

                let tid = rx "\"threadId\"\\s*:\\s*\"([^\"]+)\"" first

                Expect.isSome
                    tid
                    "codex's threadId must reach the client via structuredContent (else multi-message is impossible)"
                // multi-message: continue the SAME thread — it must remember BANANA
                let second =
                    callText
                        entries
                        replyTool.Value
                        (sprintf
                            "{\"threadId\":\"%s\",\"prompt\":\"What word did I ask you to remember? Reply with exactly that word, nothing else.\"}"
                            tid.Value)

                Expect.stringContains second "BANANA" "codex-reply must continue the SAME thread (remember BANANA)"
            finally
                client.dispose ()


let tests =
    testList
        "Galatea.App.AgentMcpEndToEndTests"
        [ testList
              "e2e"
              [ testSequencedGroup
                    "claude-mcp"
                    (unixCase
                        "MCP: the real client mounts the Claude Code server subprocess and round-trips claude / failure / claude_reply"
                        ``MCP: the real client mounts the Claude Code server subprocess and round-trips claude / failure / claude_reply``) ]
          testList
              "live"
              [ testSequencedGroup
                    "claude-mcp"
                    (testCase
                        "LIVE (opt-in): the real Claude Code agent answers, resumes a session (multi-message), and fails honestly"
                        ``LIVE (opt-in): the real Claude Code agent answers, resumes a session (multi-message), and fails honestly``)
                testSequencedGroup
                    "claude-mcp"
                    (testCase
                        "LIVE (opt-in): the real Codex agent answers and continues a thread (multi-message)"
                        ``LIVE (opt-in): the real Codex agent answers and continues a thread (multi-message)``) ] ]
