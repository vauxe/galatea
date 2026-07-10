# Security

Galatea is self-hosted. There is no shared service and no telemetry in this repo. Security depends on what external reach the owner configures for an instance.

## Model

- **Secrets:** provider keys are read at runtime from environment variables named by `keyEnv`. Config stores env-var names, never raw keys. Keys are never logged. Keep real config and env files out of git.
- **Default external tool reach is none:** an instance reaches files, processes, network endpoints, or MCP servers only after explicit tool access entries in config. A selected remote model provider contacts its configured provider endpoint outside external tool access.
- **Higher-precedence config can revoke inherited reach:** arrays replace rather than concatenate, and an empty `tools` array clears inherited external tool entries. Each `ToolAccess` entry is validated atomically after the full merge.
- **Skill directories are explicit local reads:** `skills` is not a `ToolAccess` entry, but a configured `skills` directory or the selected role's `skills/` directory lets the `skill` tool list/read procedure docs there.
- **The store is not exposed through fs tools:** `memory/`, ledger, snapshots, blobs, outbox, and wakes are protected by runtime paths and memory tools, not raw fs access.
- **`run` and stdio MCP are currently unconfined:** there is no OS sandbox yet. A configured shell command or stdio MCP command runs with this process's privileges and can reach the store. MCP Streamable HTTP endpoints are owner-trusted. `run` stays off until explicitly enabled with `"unconfined": true`, and startup warns about it. Enable only where that reach is acceptable.
- **`fs` tools are path-bounded, not sandboxed:** symlinks are resolved and paths are checked in process. This improves ergonomics; it is not a substitute for an OS sandbox.
- **Tool output is untrusted:** text, images, and structured content from tools are attributed and bounded, but can still contain prompt-injection content.
- **Capacity is separate from authority:** owner-set limits on provider spend, store growth, children, sessions, wakes, and output do not grant reach. Hitting a limit refuses the operation or stops losslessly; it never silently widens authority.

## Reporting

Report vulnerabilities privately through GitHub private vulnerability reporting. Include:

- commit or version,
- tool access and provider config shape,
- minimal reproduction,
- expected and observed behavior.
