# Security

Galatea is self-hosted. Its effective authority comes from the host process and
every configured provider, local tool, shell, skill, subagent tool surface,
peer, and MCP server.

## Trust Boundaries

- `config.json` stores provider credential locations, local roots, Docker
  Sandbox bindings, MCP commands and URLs, peers, child tool allowlists, and
  limits. Keep real
  agent directories and authentication files out of source control.
- Selecting a model provider authorizes disclosure of the bounded model context
  and use of that provider account.
- Enabling local files authorizes reads and preconditioned patches under the
  configured host path boundary. Enabling shell authorizes commands inside the
  verified Docker Sandbox workspace and policy.
- Selecting an MCP mount authorizes its executable or endpoint to receive
  arguments for committed calls and to act with its configured reach.
- Provider responses, user and peer input, skill material, local files, process
  output, and MCP declarations and results are untrusted content. Type checks,
  source labels, and byte limits preserve shape and attribution; they do not
  establish truth or remove prompt injection.
- Threads in one agent store share profile, goals, and memories. Separate agent
  directories provide separate state ownership. Scratch contexts receive an
  isolated projection but each selected tool retains its configured authority.

The complete runtime boundary is documented in
[Process and Network Boundary](docs/sandbox.md).

## Provider Credentials

API-key providers read one environment variable named by `key_env` and send its
value in request headers to the configured `base_url`. Use HTTP only for a
trusted loopback endpoint; use HTTPS otherwise.

ChatGPT providers use the selected Codex `auth.json`. Token refresh atomically
replaces that file. Keep it secret and writable, and let only one process write
it while Galatea runs. Configuration selects credential sources; it contains no
credential values.

Provider HTTP clients disable redirects and cookies. Each configured provider
kind selects one explicit wire adapter and endpoint. Response bodies and stream
events pass through bounded decoders before they enter the agent loop.

The model receives the selected profile, goals, history, memories, event,
capabilities, and content references. Provider retention, training, and access
policies are part of the selected endpoint's trust contract.

## Store Data

The agent directory contains current state, retained history, model response
evidence, tool arguments and results, reminder content, and referenced files.
Protect it with filesystem permissions and storage controls appropriate for
that data.

One file lock elects the process that runs the owner loop. Configured peer
delivery uses a restricted external inbox transaction. SQLite serialization,
foreign keys, checks, and exact catalog validation protect structural
consistency. Digest verification protects referenced-content identity.

A terminal Attempt records what one adapter returned. It does not prove that
the returned statement is true or that a higher-level goal succeeded.

## External Work

Runtime writes each external Operation and running Attempt before I/O. Console
reply, `apply_patch`, durable shell, and MCP adapters use `AtMostOnce`. A result
whose external outcome cannot be proved becomes `Indeterminate`. A
recovery-capable adapter reconciles the stable identity; other at-most-once work
blocks for explicit resolution.

Model calls use `Repeatable` because their responses do not commit agent state
until a later validated transaction. Restart recovery applies the stored policy
to every attempt left running. Local and skill reads may repeat. Peer and
subagent control operations use stable identities so repetition deduplicates
their admitted events and sessions.

This lifecycle preserves causality and uncertainty in the store. It does not
reduce the operating-system authority of a configured child process or remote
endpoint.

## Local Tools and Shell

Local file tools resolve paths from the operation's recorded working directory,
then enforce the configured root, exclusions, and link policy. The agent store
is excluded from that authority. `apply_patch` validates expected digests and
stages its targets before writing; a partial filesystem outcome is retained as
indeterminate instead of being repeated.

The durable shell enters one verified Docker Sandbox with an exact workspace
and policy fingerprint. The configured root and exclusions restrict its
starting directory. Docker Sandbox supplies the command filesystem, process,
and network boundary. Host-side worker and session files make pipe control and
captured output durable. Killing the local exec client does not prove that the
sandboxed command stopped, so that outcome remains indeterminate.

## Skills, Subagents, and Peers

Selected Agent Plugins and direct Skill packages can supply model instructions
and bounded resources. Manifest, package path, resource path, and activated
instruction digests are checked, but the text remains untrusted input.

Scratch subagents share the agent's model adapter and store. Their context omits
main-thread goals, memories, and history and includes only explicitly selected
tools. Persistent peers are bound to a store path, agent identity, default
thread, and effective delivery limits; their messages enter through bounded
Event admission.

## MCP

Stdio MCP servers run as child processes with the host process's identity and
inherited environment. Streamable HTTP servers operate at configured URLs under
the host's DNS, certificate, proxy, and egress policy.

Galatea validates the negotiated MCP revision, tool declarations, names, input
schemas, pagination, message framing, response shapes, media types, and byte
limits. Tool handlers still control the meaning and external behavior of each
accepted call.

Run unattended deployments under a service account, container, virtual
machine, or equivalent boundary whose filesystem, process, and network access
matches the intended MCP authority.

## Reporting

Do not put vulnerability details in a public issue.

- If GitHub gives you access to this repository's private security advisories,
  open a [draft security advisory](https://github.com/vauxe/galatea/security/advisories/new).
- Otherwise, use an existing private channel with a repository maintainer. If
  none is available, open a public issue containing only a request for private
  contact. Include no exploit, affected path, or secret.

In the private report, include the commit, relevant adapter configuration
shape, a minimal reproduction, and the expected and observed behavior.
