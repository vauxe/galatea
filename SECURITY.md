# Security

Galatea runs under your operating-system account and uses the tools selected
in `config.json`. Those tools may have access to files, processes, or remote
services. Request validation cannot take away permissions that a tool's
process or service already has.

## Supported versions

Until versioned releases are published, security fixes target the current
`main` branch only. Historical commits and unversioned snapshots are not
supported. This section will list supported release lines when the project
starts publishing them.

## Report a vulnerability

Do not publish vulnerability details in a public issue.

- If GitHub gives you access to this repository's private security advisories,
  open a [draft security advisory](https://github.com/vauxe/galatea/security/advisories/new).
- Otherwise, use an existing private channel with a maintainer. If none is
  available, open a public issue that asks only for private contact. Do not
  include an exploit, affected path, or secret.

Include the commit, relevant adapter configuration with secrets removed, a minimal
reproduction, and the expected and observed behavior in the private report.

## Threat model

The host account and configured adapters define Galatea's authority. The
[process and network boundary](docs/sandbox.md) specifies what each adapter can
reach and which operating-system, Docker, or remote-service control enforces
that boundary.

Treat provider responses, user input, Skill material, local files, process
output, and MCP declarations and results as untrusted content. Type checks,
source labels, and byte limits preserve shape and attribution; they do not
establish truth or prevent prompt injection.

Runtime records an action before it accesses a file, process, or service. A
timeout or interrupted client does not prove that the external action stopped.
Runtime repeats an action only when the adapter contract makes repetition safe.
Otherwise, it may check what happened to the original action. If that cannot be
established, the result remains unknown and may need an operator to resolve it.
See the [adapter contract](docs/tool-interface.md#adapter-contract) and
[operator resolution](docs/tool-interface.md#operator-resolution).

## Credentials and provider data

API-key providers read one environment variable named by `key_env` and send its
value to the configured `base_url`. Use HTTP only for a trusted loopback
endpoint; use HTTPS otherwise.

ChatGPT providers use the selected Codex `auth.json`. Token refresh atomically
replaces that file. Keep it secret and writable, and allow only one process to
write it while Galatea runs. Configuration stores credential names and paths,
not credential values.

Provider clients disable redirects and cookies. The selected provider receives
the bounded profile, goals, history, memories, triggering Event, tool
definitions, and referenced content required for one model call. Provider
retention, training, and access policies determine how it handles that data.

## Stored data

The application data directory can contain:

- current profile, goals, memories, and thread state;
- retained Event, Operation, and Attempt history;
- provider evidence, tool arguments, tool results, and reminder content;
- referenced content files and generated views;
- durable shell-session records.

Protect the application data directory and backups with appropriate filesystem
and storage controls. Generated views are readable exports, not a second
source of truth.

One file lock selects the process that owns the store and runs scheduling and
recovery. SQLite constraints and exact schema validation protect structural
consistency; digest verification protects referenced-content identity.

## Deployment checklist

- Run Galatea under an operating-system account with only the required rights.
- Protect the application data directory, backups, and authentication files.
- Pass only credentials needed by the selected provider.
- Choose local roots, exclusions, packages, MCP servers, and child tool
  lists deliberately.
- Set Docker Sandbox filesystem and network policy for model-selected commands.
- Apply host limits for CPU, memory, disk, processes, and network access.
- Restrict host egress to intended provider and MCP destinations.

Protocol limits protect decoding and retained state. Host and Docker controls
provide physical resource isolation.
