# Project MCP Servers

This directory contains MCP servers shipped with Galatea. They are external
adapters mounted through an `mcp` tool access entry and outside Semantic Core.

An `mcp` access entry is an activation candidate for either a stdio command or
an MCP Streamable HTTP URL. Use exactly one of `command` or `url`; `args` applies
only to stdio `command`. A stdio server is currently a local unconfined process
with full process privileges and instance-store reach. A Streamable HTTP
endpoint is owner-trusted and outside Galatea's process-confinement boundary. In
both cases, discovery and tool results are untrusted input. Mount only servers,
commands, and endpoints you trust.

When no durable tool effect awaits reconciliation, the current build mounts
configured servers synchronously at startup and publishes only successful
discovery results in the startup catalog. Otherwise it skips MCP activation and
catalog publication so startup reach cannot overtake the unresolved effect.
Discovered tools publish as `<prefix>_<tool>` under the naming rule in
[layout-and-config.md § Tool Access](../docs/layout-and-config.md#tool-access).
Durable dynamic activation, hot publication, drain, and crash reconciliation
remain deferred; see [README Current Status](../README.md#current-status).

## Protocol

In-repo servers are standalone stdio JSON-RPC 2.0 processes:

- requests/responses over stdin/stdout,
- diagnostics on stderr,
- `initialize`, `tools/list`, and `tools/call` supported by the reusable server module,
- complete protocol messages capped at 16 MiB and at most one active tool call.

Galatea can also mount owner-trusted MCP Streamable HTTP endpoints through `url`; responses may be JSON or `text/event-stream`.
The App applies its configured MCP call deadline and complete-message byte limit
to both stdio and HTTP transports; an oversized or malformed response fails the
mount or call rather than entering semantic history as a partial value.

Factor the reusable module into a shared library when a second in-repo server needs it.

## `Galatea.Mcp.ClaudeCode`

Wraps the Claude Code CLI as delegable tools:

- `claude`: start a one-shot task and return the answer plus a `session_id: <id>` line.
- `claude_reply`: continue a prior Claude session by `session_id`.

It runs the owner's installed `claude` binary. It does not log in, impersonate, or manage credentials.

Environment:

- `GALATEA_CLAUDE_BIN`: binary path, default `claude`.
- `GALATEA_CLAUDE_TIMEOUT_SECONDS`: subprocess timeout, default `600`.

Claude stdout and stderr are each captured under the same 16 MiB bound. An
overflow or malformed UTF-8 stream fails the tool result as a whole.

Example tool access entry:

```jsonc
{
  "kind": "mcp",
  "prefix": "claude",
  "command": "dotnet",
  "args": ["run", "--project", "mcp/Galatea.Mcp.ClaudeCode", "-c", "Release"]
}
```

## Codex

No in-repo server is needed for Codex. The Codex CLI server exposes `codex` to start a session plus a reply/continue tool carrying `threadId`; list mounted tools for the exact reply tool name. Mount it directly:

```jsonc
{
  "kind": "mcp",
  "prefix": "codex",
  "command": "codex",
  "args": ["mcp-server"]
}
```

MCP Streamable HTTP endpoint entry:

```jsonc
{
  "kind": "mcp",
  "prefix": "remote",
  "url": "http://127.0.0.1:8765/mcp"
}
```
