# Project MCP servers

This directory contains MCP servers maintained with Galatea. They are external
adapters and do not reference `Galatea.Core` or `Galatea.Runtime`.

Configure them under `tools.mcp`. Galatea initializes each server, discovers
its tools, publishes them as `<prefix>_<tool-name>`, and runs calls through
the common Operation, Attempt, and optional result-Event path.
See [Tool interface](../docs/tool-interface.md#capability-lifecycle) for those
lifecycle terms.
The protocol subset below follows the
[MCP 2025-11-25 specification](https://modelcontextprotocol.io/specification/2025-11-25).

## Reusable stdio server

`Galatea.Mcp.ClaudeCode/Server.fs` contains a small stdio JSON-RPC 2.0 server
loop. It intentionally implements the MCP `2025-11-25` subset used by Galatea,
not every feature in that protocol revision:

- `initialize` for MCP revision `2025-11-25`;
- `notifications/initialized`;
- `ping`;
- `tools/list`;
- `tools/call`;
- `notifications/cancelled` for the active call.

Requests arrive on stdin and responses leave on stdout as one UTF-8 JSON value
per line. Each message is bounded to 16,777,216 bytes. The server executes one
tool call at a time and returns `server busy` for an overlapping call.

A tool supplies a name, description, input schema, and asynchronous handler.
Returned text and image parts become an MCP result. A handler exception becomes
`isError: true` after the handler has stopped. When cleanup cannot prove that
external work stopped, the server returns a protocol failure so Galatea records
the call outcome as `Indeterminate`.

## Claude Code server

`Galatea.Mcp.ClaudeCode` exposes two tools:

- `claude` starts a Claude Code task and returns the answer, `session_id`, and
  resolved `cwd`;
- `claude_reply` resumes a prior task with its `session_id` and `cwd`.

The wrapper runs the host's authenticated `claude` executable. It passes the
prompt through the child's redirected stdin and uses the argument list only for
fixed options, the resume identity, and CLI switches.

| environment variable | default | purpose |
|---|---|---|
| `GALATEA_CLAUDE_BIN` | `claude` | executable path or command name |
| `GALATEA_CLAUDE_TIMEOUT_SECONDS` | `600` | positive subprocess deadline in seconds |

One prompt is bounded to 10,000,000 UTF-8 bytes. Captured stdout and stderr are
each bounded to 16,777,216 bytes and decoded as strict UTF-8. Cancellation,
timeout, and pipe failure stop the process tree and wait for it to exit. Server
shutdown also stops tracked Claude processes.

Claude's JSON result must contain a consistent result subtype, `session_id`,
and `is_error`. A nonzero exit, CLI error result, malformed JSON, or bounded I/O
failure becomes an MCP error result. Failure text includes bounded session and
working-directory details when Claude supplied them.

## Build and mount

From the repository root, restore dependencies and build the server:

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build mcp/Galatea.Mcp.ClaudeCode/Galatea.Mcp.ClaudeCode.fsproj \
  --no-restore -c Release -v quiet -m:1
```

The following stdio mount assumes Galatea starts in the repository root. Use
an absolute project path when the process has another working directory.

```json
{
  "model": { "kind": "stub" },
  "tools": {
    "mcp": [
      {
        "prefix": "claude",
        "discovery_timeout_ms": 30000,
        "call_timeout_ms": 600000,
        "transport": {
          "kind": "stdio",
          "command": "dotnet",
          "arguments": [
            "run",
            "--project",
            "mcp/Galatea.Mcp.ClaudeCode/Galatea.Mcp.ClaudeCode.fsproj",
            "-c",
            "Release",
            "--no-build"
          ],
          "max_message_bytes": 16777216
        }
      }
    ]
  }
}
```

This publishes `claude_claude` and `claude_claude_reply`.

The command runs with the host process's permissions and authentication. Place
the agent and server inside the operating-system boundary intended for their
filesystem, process, and network access. See
[Process and Network Boundary](../docs/sandbox.md).
