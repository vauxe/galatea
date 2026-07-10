# Security

Galatea is self-hosted, with no shared service or repository telemetry. Security
depends on the reach and provider access configured by the owner.

## Current Boundaries

- Provider keys come from environment variables named by `keyEnv`; config stores
  names, not raw keys. Keep real config and environment files out of git.
- External tool reach is opt-in. Selecting a model provider is separate: it
  authorizes provider cost and disclosure of the assembled frame, not tool reach.
- Configured skill directories are explicit local reads available to the `skill`
  product tool; they are not `ToolAccess` grants.
- Raw filesystem tools do not expose the store's event history, memory,
  snapshots, blobs, outbox, or wakes.
- `run` and stdio MCP are currently unconfined. They execute with this process's
  privileges and can reach the store. `run` requires `"unconfined": true` and
  emits a startup warning. Streamable HTTP MCP endpoints are owner-trusted.
- `fs` tools are path-bounded in process, not OS-sandboxed. Symlink resolution
  and path checks do not replace confinement.
- Tool and provider output is untrusted content even when attributed and
  bounded; it may be false, stale, or prompt-injecting.

## Target Contract

[ARCHITECTURE.md](ARCHITECTURE.md) additionally requires revocable config
layers, ingress-bound principals, separate semantic and operational records,
attempt-before-external-IO authority, `Returned | Refused | Uncertain`, bounded
reconciliation without blind replay, and resource limits that never grant
reach. `Returned` proves only that the bound adapter supplied content, not that
the content is true or its business goal succeeded.

These are design requirements, not current security claims until the alignment
items in [README.md § Current Status](README.md#current-status) are verified in
implementation.

## Reporting

Report vulnerabilities privately through GitHub private vulnerability
reporting. Include:

- commit or version,
- tool access and provider config shape,
- minimal reproduction,
- expected and observed behavior.
