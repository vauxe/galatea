# Security

Galatea is self-hosted and has no shared service or repository telemetry.
Security depends on the provider and tool authority granted by the owner.

## Current Boundaries

- Config stores environment-variable names from `keyEnv`, never raw provider
  keys. Keep real config and environment files out of git.
- Provider authority is separate from tool authority. Selecting a provider
  authorizes frame disclosure and provider cost; it grants no tool reach.
- A role's optional `skills/` directory, or an explicit absolute override, is a
  direct local-read source for the built-in `skill` tool. The reader reaches no
  other role path. The selected directory and its host filesystem are
  owner-trusted live input. Flat-name, final-link, and seekable-handle checks are
  validation, not confinement against hard links, mounts, or races. Unix opens
  atomically refuse the final link and are non-blocking, so stream-like entries
  cannot wait for a peer.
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

[Architecture invariants](ARCHITECTURE.md#invariants) own the cross-boundary
safety rules:

- durable attempt before provider dispatch or effectful tool IO (I2–I3);
- three-state tool outcomes, independent quiescence, and reconcile without
  replay (I3, I6);
- blob publication before reference (I4);
- explicit provider and tool authority (I5).

`Returned` proves only that the bound adapter supplied content. It does not
prove the content is true or that the intended business result occurred.

[README Current Status](README.md#current-status) separates implemented and
deferred boundaries. [Sandbox Boundary](docs/sandbox.md) describes current
unconfined execution; it does not define a future backend contract.

## Reporting

Do not put vulnerability details in a public issue.

- If GitHub gives you access to this repository's private Security advisories,
  open a [draft security advisory](https://github.com/vauxe/galatea/security/advisories/new).
- Otherwise, use an existing private channel
  with the owner. If none is available, open a public issue containing only a
  request for private contact; include no exploit, affected path, or secret.

In the private report, include:

- commit or version;
- provider and tool config shape;
- minimal reproduction;
- expected and observed behavior.
