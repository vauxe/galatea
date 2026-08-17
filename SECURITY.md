# Security

Galatea is self-hosted. The host owns operational logging and telemetry.
Security depends on the host, configured providers and tools, credentials, and
the execution boundary around the process.

## Trust Boundaries

- `config.json` stores environment-variable names and credential identities,
  never API-key values. Keep real agent directories and credential files out of
  source control.
- Selecting a model authorizes bounded context disclosure and provider cost. It
  grants no filesystem, process, MCP, peer, or other tool authority.
- Provider retention and training policies belong to the selected endpoint's
  trust contract. Request options do not create confinement or a retention
  guarantee.
- Agent Skills are host-trusted instruction sources under the selected agent's
  `skills/` directory. Their text is model input. It cannot add a tool,
  credential, permission, or safety property.
- MCP discovery and every provider or tool result are untrusted input. Source
  recording and size bounds do not make content true or safe from prompt
  injection.
- Threads in one agent store share profile, goals, and memory. Use separate
  agent directories and explicit peer bindings when principals require
  mechanical state separation.

## Provider Credentials

Galatea binds each model attempt to one configured provider, endpoint, account,
model, transport, and credential principal. Provider HTTP clients do not
follow redirects. Credential headers are resolved and validated at the last
application-controlled boundary before network I/O.

A provider 401 marks the credential used by that exact request. Refresh may
prepare a later Runtime-owned attempt but never redispatches the rejected model
request inside the transport. ChatGPT subscription access keeps the selected
Codex principal fixed, rejects duplicate authority-bearing fields and principal
changes, and atomically writes a rotated credential. The selected `auth.json`
file must have one writer while Galatea runs.

See [Provider Boundary](docs/providers.md) for the complete provider-wire and
credential contract.

## Local Execution

The implemented local-file and shell adapters are explicitly unconfined.
Configured roots, exclusions, normalized paths, detected-link checks, and
process-group ownership enforce permissions and recovery rules. They do not
confine hard links, mounts, filesystem races, network, IPC, descendants, or
credentials.

The App automatically excludes its selected agent directory from configured
local-file reach. Because the current adapter cannot exclude every possible
alias mechanically, untrusted or unattended local actions require an external
container, virtual machine, service account, or equivalent boundary that
enforces the required reach.

Stdio MCP servers are also unconfined child processes with Galatea's OS
privileges. Streamable HTTP MCP endpoints are remote services trusted for their
configured reach; URL validation and response limits do not constrain the
remote service.

The current execution boundary is defined in
[Sandbox Boundary](docs/sandbox.md).

## External Effects

The runtime applies these rules to provider calls, tools, replies, subagents,
and peer messages:

- one physically fenced dispatcher owns outbound work for a store;
- each attempt records the exact request, adapter, stable authority identity,
  current policy digest, resource reservation, and recovery rule before I/O;
- authority revocation blocks later authorization but cannot undo an attempt
  already authorized;
- invocation outcome and effect settlement remain separate;
- uncertain outcomes and effects that may still run remain visible and block
  conflicting work;
- recovery addresses the same stable call or handle and repeats only when the
  adapter can deduplicate it or repetition is proven safe;
- discovered descriptions and schemas cannot grant permission, assert safety,
  or narrow conflicts.

An observation proves only what its bound adapter observed. It does not prove
the content is true or that a higher-level goal succeeded.

## Reporting

Do not put vulnerability details in a public issue.

- If GitHub gives you access to this repository's private security advisories,
  open a [draft security advisory](https://github.com/vauxe/galatea/security/advisories/new).
- Otherwise, use an existing private channel with a repository maintainer. If
  none is available, open a public issue containing only a request for private
  contact; include no exploit, affected path, or secret.

In the private report, include the commit or version, provider and tool
configuration shape, a minimal reproduction, and the expected and observed
behavior.
