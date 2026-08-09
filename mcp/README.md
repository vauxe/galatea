# Project MCP Servers

This directory contains MCP servers shipped with Galatea. They are external
adapters mounted through an `mcp` tool entry and remain outside
`src/Galatea.Runtime` and `src/Galatea.Core`.

Each entry selects exactly one transport:

- stdio: `command`, `arguments`, and `max_message_bytes`;
- Streamable HTTP: absolute `url` and `max_response_bytes`.

A stdio server is an unconfined local process with Galatea's privileges and
store access. An HTTP endpoint is host-configured and outside Galatea's process
boundary. Discovery and results are untrusted on both transports. Mount only
servers, commands, and endpoints you trust.

Mounting and tool publication follow
[MCP Configuration](../docs/layout-and-config.md#mcp). New MCP
reach cannot overtake a conflicting unknown or running tool call, and only
successful validated discoveries enter the offered tool set. Tools publish
as `<prefix>_<tool>`.

A provider-specific session exposed by one of these tools is a running tool
call, not Galatea model continuity or agent state. Its adapter supplies the
stable identity, limits, conflicts, and recovery rules.
Core and Runtime do not depend on provider session semantics.

## Protocol

In-repository servers are standalone stdio JSON-RPC 2.0 processes:

- requests and responses use stdin/stdout;
- diagnostics use stderr;
- the reusable server module supports `initialize`, `tools/list`, and
  `tools/call`;
- each complete stdio request and response is limited to 16 MiB;
- at most one tool call is active.

Galatea also mounts host-configured Streamable HTTP endpoints. Responses may be
JSON or `text/event-stream`. Both transports use the configured MCP call
deadline. The configured transport byte limit applies
to one stdio message in either direction, one HTTP JSON response body, or the
aggregate body of one HTTP SSE response. An oversized or malformed value fails
as a whole; no partial value is accepted as tool evidence.

On either transport, the client:

- answers base `ping` requests;
- returns a JSON-RPC error for unsupported server-initiated methods;
- bounds reverse requests and correlates each with its originating call.

If an HTTP server rejects an expired session with 404, Galatea does not replay
that call. The next model-requested call first creates a new session.

## `Galatea.Mcp.ClaudeCode`

This server wraps the Claude Code CLI installed on the host:

- `claude` starts one task and returns the answer plus `session_id` and resolved
  `cwd` lines;
- `claude_reply` continues a session using both returned values.

The server does not log in, impersonate a user, or manage credentials.

| environment variable | default | purpose |
|---|---|---|
| `GALATEA_CLAUDE_BIN` | `claude` | Claude executable path. |
| `GALATEA_CLAUDE_TIMEOUT_SECONDS` | `600` | Subprocess timeout in seconds. |

Prompts first arrive as `tools/call` arguments on the server's MCP JSON-RPC
stdin. The wrapper never puts them in the Claude child process argv; it forwards
them to that child's separate redirected stdin under a decimal 10 MB piped-input
limit. Stdout and stderr each have a 16 MiB limit. Overflow or malformed UTF-8
fails the complete result.

```json
{
  "prefix": "claude",
  "authority": "claude-code",
  "credential": "host-claude-login",
  "discovery_timeout_ms": 30000,
  "call_timeout_ms": 600000,
  "transport": {
    "kind": "stdio",
    "command": "dotnet",
    "arguments": ["run", "--project", "mcp/Galatea.Mcp.ClaudeCode", "-c", "Release"],
    "max_message_bytes": 16777216
  }
}
```

## Codex

Codex needs no in-repository wrapper. Its MCP server exposes `codex` to start a
session and a reply/continue tool carrying `threadId`. List mounted tools to get
the exact reply tool name.

```json
{
  "prefix": "codex",
  "authority": "codex",
  "credential": "host-codex-login",
  "discovery_timeout_ms": 30000,
  "call_timeout_ms": 600000,
  "transport": {
    "kind": "stdio",
    "command": "codex",
    "arguments": ["mcp-server"],
    "max_message_bytes": 16777216
  }
}
```

Example Streamable HTTP entry:

```json
{
  "prefix": "remote",
  "authority": "remote-service",
  "credential": "host-configured-remote-principal",
  "discovery_timeout_ms": 30000,
  "call_timeout_ms": 600000,
  "transport": {
    "kind": "http",
    "url": "http://127.0.0.1:8765/mcp",
    "max_response_bytes": 16777216
  }
}
```
