# Tool Access

Tool access entries are explicit owner decisions about external reach. The example config
adds no external tool access by itself. Config layers merge arrays, so entries from
earlier layers still apply. Add entries to `tools` only when you accept the reach
described here.

Inward tools such as `recall`, `status`, `find_tool`, memory tools, `wake`,
`skill`, and `spawn` are built in and are not enabled through
these entries.

## Files

`fs` gives bounded file reads and writes. It cannot expose the store, including
`state.sqlite`, `memory/`, `status/`, `blobs/`, or `logs/`.

```jsonc
{
  "kind": "fs",
  "reads": ["/srv/galatea-workspace"],
  "writes": ["/srv/galatea-workspace"]
}
```

## Shell

`run` is unconfined until OS sandboxing exists. Enable it only on a machine where
arbitrary command execution is acceptable. `timeout` is in seconds.

```jsonc
{
  "kind": "run",
  "unconfined": true,
  "timeout": 120
}
```

## MCP

Stdio MCP servers are local unconfined processes. MCP Streamable HTTP endpoints
are trusted endpoints and are not constrained by `allowedHosts`. Mount only
servers you trust with the effective privileges of the Galatea process. Use
exactly one of `command` or `url`; `args` applies only to stdio `command`.

```jsonc
{
  "kind": "mcp",
  "command": "npx",
  "args": ["-y", "@modelcontextprotocol/server-filesystem", "/srv/galatea-workspace"],
  "prefix": "files"
}
```

```jsonc
{
  "kind": "mcp",
  "command": "dotnet",
  "args": ["run", "--project", "mcp/Galatea.Mcp.ClaudeCode", "-c", "Release"],
  "prefix": "claude"
}
```

```jsonc
{
  "kind": "mcp",
  "command": "codex",
  "args": ["mcp-server"],
  "prefix": "codex"
}
```

```jsonc
{
  "kind": "mcp",
  "url": "http://127.0.0.1:8765/mcp",
  "prefix": "local"
}
```
