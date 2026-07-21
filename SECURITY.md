# Security

Galatea is self-hosted and has no shared service or repository telemetry.
Security depends on the provider and tool authority granted by the owner.

## Current Boundaries

- Config stores environment-variable names from `keyEnv`, never raw provider
  keys. Keep real config and environment files out of git.
- Provider authority is separate from tool authority. Selecting a provider
  authorizes frame disclosure and provider cost; it grants no tool reach.
- A configured skills directory is an explicit local read for the built-in
  `skill` tool, not an external-tool grant.
- Galatea has no built-in raw filesystem tool. Path checks are not confinement.
  A future project-owned filesystem tool requires an OS-backed boundary. An
  owner-mounted MCP adapter may expose filesystem access under its own trust
  boundary.
- `run` and stdio MCP are unconfined and execute with Galatea's OS privileges.
  They can modify the instance store. The single-writer lock coordinates
  Galatea processes; it does not defend against arbitrary code using the same
  identity. `run` requires `"unconfined": true` and emits a startup warning.
  Streamable HTTP MCP endpoints are owner-trusted.
- Provider and tool output remains untrusted even when attributed and bounded.
  It may be false, stale, or prompt-injecting.

## Effect Contract

[Architecture invariants](ARCHITECTURE.md#invariants) own the binding rules:

- durable attempt before provider dispatch or effectful tool IO (I2–I3);
- three-state tool outcomes, independent quiescence, and reconcile without
  replay (I3, I6);
- blob publication before reference (I4);
- explicit provider and tool authority (I5).

`Returned` proves only that the bound adapter supplied content. It does not
prove the content is true or that the intended business result occurred.

[README Current Status](README.md#current-status) separates implemented and
deferred boundaries. [Sandbox Boundary](docs/sandbox.md) describes current
unconfined execution and requirements for a future managed backend.

## Reporting

Use GitHub private vulnerability reporting. Include:

- commit or version;
- provider and tool config shape;
- minimal reproduction;
- expected and observed behavior.
