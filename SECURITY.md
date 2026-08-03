# Security

Galatea is self-hosted and has no shared service or repository telemetry.
Security depends on the capabilities and credentials supplied by the host.

This file owns security claims. [README Current Status](README.md#current-status)
alone tracks which target capabilities are implemented.

## Security Boundaries

- Configuration stores environment-variable names from `keyEnv`, never raw
  provider keys. Keep real configuration and environment files out of git.
- Provider permission is separate from tool permission. Selecting a provider
  authorizes context disclosure and provider cost; it grants no host tool
  reach or external-effect authority.
- Provider retention is part of the selected endpoint's trust contract.
  Request options do not create a confinement or retention guarantee.
- A role's optional `skills/` directory, or an explicit absolute override, is a
  direct local-read source for the built-in `skill` tool. The reader reaches no
  other role path. The selected directory and its host filesystem are
  host-trusted live input. Flat-name, final-link, and seekable-handle checks are
  validation, not confinement against hard links, mounts, or races. On Unix, the
  reader atomically rejects a final symbolic link and opens files in
  non-blocking mode, so stream-like entries cannot wait for a peer.
- Galatea currently has no built-in raw filesystem tool; the target local tools
  are tracked as deferred in the README. Path checks are not confinement.
  Those tools use the host process identity unless the deployment supplies a
  managed adapter through configuration. A configured MCP adapter retains its
  own trust boundary.
- `run` and stdio MCP are unconfined and execute with Galatea's OS privileges.
  They can modify the selected store. The single-writer lock coordinates
  Galatea processes; it does not defend against arbitrary code using the same
  identity. `run` requires `"unconfined": true` and emits a startup warning.
  These adapters do not satisfy the target state-integrity boundary. Streamable
  HTTP MCP endpoints are host-configured and trusted for their declared reach.
- Provider and tool output remains untrusted even when its source is recorded
  and its size is bounded. It may be false, stale, or prompt-injecting. Target
  model context keeps profile and tool definitions structurally separate from
  this data, but no representation can guarantee model obedience.

## External Effects

The target cross-boundary rules live under
[Actions](ARCHITECTURE.md#actions) and
[Layout and Configuration](docs/layout-and-config.md):

- provider, tool, credential, disclosure, and resource grants remain separate
  parts of the effective configuration;
- threads in one store share profile, goals, and memory and cannot mechanically
  isolate information from each other; principals that require isolation use
  separate stores and capability bindings;
- agent state, configuration, and credential stores remain outside
  model-invoked filesystem and process capabilities;
- one current dispatcher owns provider calls and action dispatch for each
  store, and a replacement cannot dispatch until the former one is prevented
  from sending;
- every outbound action, including reply delivery and child tool calls, has a
  stable identity and an exact recorded request;
- current host authority is part of durable attempt authorization; revocation
  blocks later authorization but cannot undo an attempt already authorized;
- invocation outcome and effect settlement remain separate; uncertain outcomes
  and effects that may still run remain visible and block conflicting work;
- untrusted discovery cannot grant safety properties used for concurrency or
  retry.

Observed evidence proves only what the bound adapter observed. It does not
prove the content is true or that the intended business result occurred.

[README Current Status](README.md#current-status) separates implemented and
deferred boundaries. [Sandbox Boundary](docs/sandbox.md) defines both the
honest `unconfined` case and the managed boundary required for target state
integrity.

## Reporting

Do not put vulnerability details in a public issue.

- If GitHub gives you access to this repository's private security advisories,
  open a [draft security advisory](https://github.com/vauxe/galatea/security/advisories/new).
- Otherwise, use an existing private channel with a repository maintainer. If
  none is available, open a public issue containing only a request for private
  contact; include no exploit, affected path, or secret.

In the private report, include:

- commit or version;
- provider and tool configuration shape;
- minimal reproduction;
- expected and observed behavior.
