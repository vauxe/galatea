# Project MCP Servers

This directory contains MCP servers shipped with Galatea. They are external
adapters mounted through an `mcp` tool entry and remain outside both Runtime and
Core.

Each entry selects exactly one transport:

- stdio: `command` plus optional `args`;
- Streamable HTTP: absolute `url`.

A stdio server is an unconfined local process with Galatea's privileges and
instance-store reach. An HTTP endpoint is owner-trusted and outside Galatea's
process boundary. Discovery and results are untrusted on both transports. Mount
only servers, commands, and endpoints you trust.

When no durable tool effect awaits reconciliation, Galatea mounts servers
synchronously at startup and publishes only successful discoveries. Otherwise
it skips MCP mounting, so new reach cannot overtake the unresolved effect.
Tools publish as `<prefix>_<tool>` under the
[tool naming rules](../docs/layout-and-config.md#tool-access).
The resulting catalog is fixed for the process lifetime.

## Protocol

In-repository servers are standalone stdio JSON-RPC 2.0 processes:

- requests and responses use stdin/stdout;
- diagnostics use stderr;
- the reusable server module supports `initialize`, `tools/list`, and
  `tools/call`;
- each complete stdio request and response is limited to 16 MiB;
- at most one tool call is active.

Galatea also mounts owner-trusted Streamable HTTP endpoints. Responses may be
JSON or `text/event-stream`. Both transports use the configured MCP call
deadline. The client-side `maxResponseBytes` limit, 16 MiB by default, applies
to one stdio message in either direction, one HTTP JSON response body, or the
aggregate body of one HTTP SSE response. An oversized or malformed value fails
as a whole; no partial value enters semantic history.

On either transport, the client:

- answers base `ping` requests;
- returns a JSON-RPC error for unsupported server-initiated methods;
- bounds reverse requests and correlates each with its originating call.

If an HTTP server rejects an expired session with 404, Galatea does not replay
that call. The next owner-initiated call first creates a new session.

Move the reusable module into a shared library when a second in-repository
server needs it.

## `Galatea.Mcp.ClaudeCode`

This server wraps the owner's installed Claude Code CLI:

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

```jsonc
{
  "kind": "mcp",
  "prefix": "claude",
  "command": "dotnet",
  "args": ["run", "--project", "mcp/Galatea.Mcp.ClaudeCode", "-c", "Release"]
}
```

## Codex

Codex needs no in-repository wrapper. Its MCP server exposes `codex` to start a
session and a reply/continue tool carrying `threadId`. List mounted tools to get
the exact reply tool name.

```jsonc
{
  "kind": "mcp",
  "prefix": "codex",
  "command": "codex",
  "args": ["mcp-server"]
}
```

Example Streamable HTTP entry:

```jsonc
{
  "kind": "mcp",
  "prefix": "remote",
  "url": "http://127.0.0.1:8765/mcp"
}
```
