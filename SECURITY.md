# Security

Galatea runs under your operating-system account. It uses the tools selected in
`config.json`. These tools can access files, processes, or remote services within
their permissions. Request validation cannot remove permissions that a tool
process or service already has.

## Supported versions

Until the project publishes versioned releases, security fixes target only the
current `main` branch. The project does not support historical commits or
unversioned snapshots.

## Report a vulnerability

Do not publish vulnerability details in a public issue.

1. If GitHub permits access to private security advisories, open a
   [draft security advisory](https://github.com/vauxe/galatea/security/advisories/new).
2. Otherwise, contact a maintainer through an existing private channel.
3. If no private channel is available, open a public issue that requests only
   private contact.

Do not include an exploit, affected path, or secret in the public issue.
In the private report, identify the commit and include the relevant adapter
configuration with secrets removed. Give the minimum reproduction steps.
Describe the expected behavior and the observed behavior.

## Threat model

The host account and configured adapters define Galatea's authority. The
[process and network boundary](docs/sandbox.md) specifies the resources that each
adapter can access. It also identifies the operating-system, Docker, or remote
service controls that enforce each boundary.

Treat provider responses, user input, Skill material, local files, and process
output as untrusted content. Apply the same rule to MCP declarations and
results. Type checks and byte limits restrict data shape and size. Source
labels identify attribution. These controls do not establish truth or prevent
prompt injection.

[Instruction trust and precedence](docs/layout-and-config.md#instruction-trust-and-precedence) defines workspace instruction loading and intended conflict handling.

Before an adapter executes a Call, Runtime saves the Call and its running
Attempt.
A Call records one action; an Attempt records one execution of that action.
A timeout or client interruption does not prove that the external action
stopped. Runtime repeats an action only when the adapter contract makes
repetition safe.

For other actions, Runtime can check the original outcome through the adapter.
If it cannot establish the outcome, that outcome remains unknown. An authorized
operator may need to resolve it. See the
[adapter contract](docs/tool-interface.md#adapter-contract) and
[operator resolution](docs/tool-interface.md#operator-resolution).

## Credentials and provider data

API-key providers read the environment variable named by `key_env` when they
authorize a request. They send its value to the configured `base_url`.
Use HTTP only for a trusted loopback endpoint. Use HTTPS for other endpoints.

ChatGPT providers use the selected Codex `auth.json`. Token refresh replaces
that file atomically. Protect the file from unauthorized access and retain
write permission. While Galatea runs, allow only one process to write the file.
Configuration stores credential names and paths, not credential values.

Provider clients disable redirects and cookies. For each model request, the
selected provider receives instructions, conversation, selected tool definitions,
and required content. The provider's policies determine data retention, access,
and use for training.

## Stored data

The application data directory can contain the following data:

| data | contents |
|---|---|
| instructions and state | identity instructions and Session state |
| retained history | Input, Call, and Attempt records |
| model and tool data | provider envelopes, tool arguments, and tool results |
| referenced content | content files addressed by retained references |
| shell state | durable shell-session records |

A Session holds a conversation and its work. An Input records content admitted
to a Session. A provider envelope holds native provider metadata.
Protect the application data directory and backups with filesystem and storage
access controls.

A file lock allows one process to own the store, schedule work, and recover
interrupted work. SQLite constraints and exact schema validation protect
structural consistency. Digest verification checks that referenced content
matches its recorded hash.

## Deployment checklist

- Run Galatea under an operating-system account with only the required rights.
- Protect the application data directory, backups, and authentication files.
- Pass only the credentials that the selected provider needs.
- Select local roots, exclusions, packages, MCP servers, and child tool lists
  for the intended task authority.
- Set Docker Sandbox filesystem and network policy for commands that the model
  selects.
- The shell can write the whole workspace, including `.git`. Git hooks and
  configuration written there run on the host. Review them, or mount `.git`
  read-only in the sandbox if the model does not need to commit.
- Apply host limits for CPU, memory, disk, processes, and network access.
- Restrict host network output to the intended provider and MCP destinations.

Protocol limits restrict decoding and retained state. Host and Docker controls
provide physical resource isolation.
