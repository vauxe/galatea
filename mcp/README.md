# mcp — the project's own MCP servers

MCP (Model Context Protocol) servers this project ships so a Galatea instance can reach a capability as plain world tools
behind the one `Invoke` verb. These are **world adapters, not the body**: they live outside `src/` and reference no
core. The runtime mounts them with its existing MCP client (`Galatea.App/Mcp.fs`) via an `mcp` tool grant — zero core
change. Like any world reach, they are owner-provisioned and bounded by the `Capability` membrane, and a mounted server
runs **unconfined** (full process privileges); mount only servers you trust.

Each is a standalone stdio server: newline-delimited JSON-RPC 2.0 on stdin/stdout, diagnostics on stderr. The reusable
`Server` module (the JSON-RPC loop + the `initialize` / `tools/list` / `tools/call` handshake) currently lives with the
first server below; factor it into a shared library when a second server needs it.

## Servers

### Galatea.Mcp.ClaudeCode

Exposes the **Claude Code** CLI as two delegable tools, so an instance can dispatch work to a Claude Code agent:

- `claude` — run a one-shot task; returns the answer and a `session_id: <id>` line.
- `claude_reply` — continue a session by its `session_id`.

It shells out to whatever `claude` the owner is logged into (subscription or API key) — it neither logs in nor
impersonates; it just runs the official binary. `GALATEA_CLAUDE_BIN` overrides the binary path (default `claude`).

Mount it from `galatea.config.json`'s `tools` (sibling to a built `claude_reply`-capable `claude`):

```jsonc
{ "kind": "mcp", "prefix": "claude",
  "command": "dotnet",
  "args": ["run", "--project", "mcp/Galatea.Mcp.ClaudeCode", "-c", "Release"] }
```

`GALATEA_CLAUDE_TIMEOUT_SECONDS` (default 600) bounds a single `claude` subprocess.

For **Codex**, no server here is needed — the Codex CLI ships its own MCP server (`codex mcp-server`),
exposing `codex` (start a session) and `codex-reply` (continue by `threadId`); mount it directly:

```jsonc
{ "kind": "mcp", "prefix": "codex", "command": "codex", "args": ["mcp-server"] }
```
