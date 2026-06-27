# Security

Galatea is self-hosted. There is no shared service and no telemetry in this repo. Security depends on what the owner grants to an instance.

## Model

- **Secrets:** provider keys are read at runtime from environment variables named by `keyEnv`. Config stores env-var names, never raw keys. Keys are never logged. Keep real config and env files out of git.
- **Default world/tool reach is none:** an instance reaches files, processes, tool network, or MCP servers only after explicit tool grants in config. A selected remote mind provider contacts its configured provider endpoint outside world-tool grants.
- **Skill directories are explicit local reads:** `skills` is not a world `Capability` grant, but a configured `skills` directory or the selected role's `skills/` directory lets the built-in skill reader list/read procedure docs there.
- **The store is not grantable through fs tools:** `memory/`, ledger, snapshots, blobs, outbox, and wakes are protected by runtime paths and memory tools, not raw fs grants.
- **`run` and stdio MCP are currently unconfined:** there is no OS sandbox yet. A granted shell command or stdio MCP command runs with this process's privileges and can reach the store. HTTP/SSE MCP mounts are owner-trusted endpoints and are not egress-allowlist-vetted. `run` stays off until explicitly enabled with `"unconfined": true`, and startup warns about it. Enable only where that reach is acceptable.
- **`fs` tools are path-bounded, not sandboxed:** symlinks are resolved and paths are checked in process. This improves ergonomics; it is not a substitute for an OS sandbox.
- **Tool output is untrusted:** text, images, and structured content from tools are attributed and bounded, but can still contain prompt-injection content.

## Reporting

Report vulnerabilities privately through GitHub private vulnerability reporting. Include:

- commit or version,
- tool grants and provider config shape,
- minimal reproduction,
- expected and observed behavior.
