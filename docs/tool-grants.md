# Tool Grants

Tool grants are explicit owner decisions about world reach. The example config
adds no world-tool grants by itself. Config layers merge arrays, so grants from
earlier layers still apply. Add entries to `tools` only when you accept the reach
described here.

Inward tools such as `recall`, `status`, `find_tool`, memory tools, `wake`, skill
reading, and `spawn` are built in and are not enabled through these grants.

## Files

`fs` grants bounded file reads and writes. It cannot grant the store, including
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
arbitrary command execution is acceptable.

```jsonc
{
  "kind": "run",
  "unconfined": true,
  "timeout": 120
}
```

## MCP

Stdio MCP servers are local unconfined processes. HTTP/SSE MCP servers are
trusted endpoints and are not egress-allowlist-vetted. Mount only servers you
trust with the effective privileges of the Galatea process.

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
