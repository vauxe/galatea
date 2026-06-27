# Project MCP Servers

This directory contains MCP servers shipped with Galatea. They are world adapters: mounted through an `mcp` tool grant and outside the core runtime.

An `mcp` grant mounts either a stdio command or an HTTP/SSE endpoint. A stdio server is a local unconfined process with full process privileges and store reach. An HTTP/SSE server is an owner-trusted endpoint and is not egress-allowlist-vetted. In both cases, tool results are untrusted input. Mount only servers, commands, and endpoints you trust.

## Protocol

Servers are standalone stdio JSON-RPC 2.0 processes:

- requests/responses over stdin/stdout,
- diagnostics on stderr,
- `initialize`, `tools/list`, and `tools/call` supported by the reusable server module.

Factor the reusable module into a shared library when a second in-repo server needs it.

## `Galatea.Mcp.ClaudeCode`

Wraps the Claude Code CLI as delegable tools:

- `claude`: start a one-shot task and return the answer plus a `session_id: <id>` line.
- `claude_reply`: continue a prior Claude session by `session_id`.

It runs the owner's installed `claude` binary. It does not log in, impersonate, or manage credentials.

Environment:

- `GALATEA_CLAUDE_BIN`: binary path, default `claude`.
- `GALATEA_CLAUDE_TIMEOUT_SECONDS`: subprocess timeout, default `600`.

Example grant:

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
