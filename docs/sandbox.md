# Process and Network Boundary

Galatea separates semantic authority from execution authority. Core decides
which typed transition is valid. Runtime durably orders the intent and outcome.
The App adapter and its execution environment determine what external resources
the call can reach.

## Agent Activation

The process account owns the selected agent directory. That directory contains
configuration, seed and package material, current state, causal history,
provider evidence, capability arguments and results, content objects, generated
views, and shell-session records. Filesystem permissions protect this material
at rest.

`agent.lock` elects one scheduler and recovery owner. A configured peer may use
the restricted SQLite inbox to admit one bounded Event while the owner runs.
The inbox cannot claim Operations, execute capabilities, or change state.

Startup preserves this order:

1. `AgentActivation` selects the agent directory, parses strict configuration,
   resolves limits, validates selected Agent Plugin manifests, and verifies the
   configured Docker Sandbox;
2. Runtime opens the store and validates the exact SQLite catalog;
3. Runtime settles abandoned model Attempts without calling a provider;
4. App activates Skills, built-in adapters, MCP mounts, and the provider, then
   freezes the capability registry;
5. Runtime recovers pending capability Attempts by their stored fingerprints.

## Docker Sandbox Shell

The production shell is bound to one pre-created Docker Sandbox using the
`shell` agent. Configuration grants one workspace path. The local tool root and
the sandbox workspace are identical, and the agent directory is outside that
tree.

Activation verifies the CLI version, exact sandbox row, workspace mount, and
current policy. Those values contribute to the shell capability fingerprint.
Galatea reads the policy again before planning each new command and refuses the
command when the policy cannot be read or its digest changed. Commands enter
the sandbox through `sbx exec` with an explicit working directory and
`/bin/sh -c`.

Docker Sandbox supplies the command VM, filesystem isolation, process boundary,
and network policy. Galatea supplies durable request identity, pipe capture,
result retention, Attempt deadlines, and reconciliation. A Runtime deadline
does not assert that a sandboxed process stopped. Killing the local exec client
does not prove remote termination, so that path remains indeterminate. Docker
enforces the effective policy if it changes after Galatea's pre-launch check.

## Host-Side Adapters

Other adapters retain their own explicit authority:

| adapter | authority |
|---|---|
| local `open`, `search`, `apply_patch` | configured host root, exclusions, link policy, and process account |
| model provider | configured URL, named credential source, host TLS and egress policy |
| stdio MCP | configured executable and arguments under the host process account |
| Streamable HTTP MCP | configured URL under host TLS and egress policy |
| Skills and plugins | selected files below the agent directory; instructions only |
| scratch subagent | selected existing capability subset and shared host registry |
| persistent peer | one configured receiver store and its restricted Event inbox |

A local file patch can change only paths admitted by its application authority,
but the host operating system still owns the actual filesystem permission. A
stdio MCP server receives the environment and operating-system authority of its
child process. Selecting its command authorizes that server to publish tools
and receive committed call arguments.

Package and Skill activation reads instructions and resources. It does not
execute package content or grant credentials. Installation and package
selection are host-policy actions applied before the next activation.

## External Outcomes

Runtime records a capability Operation and running Attempt before external I/O.
Replay policy reflects the adapter's real boundary:

- repeatable reads may execute again after interruption;
- stable peer and subagent identities turn retry into exact admission lookup;
- file patches, shell control, console replies, and general MCP calls use
  at-most-once behavior;
- a recovery-capable shell reconciles the same durable session and request;
- an external result that cannot be proved becomes `Indeterminate`.

These rules preserve semantic evidence. Operating-system, Docker, provider, and
remote-server controls still own CPU, memory, disk, process count, network
reachability, and physical resource lifetime.

## Extension Guidance

A new adapter declares its authority in configuration and incorporates every
behavior-affecting non-secret value into its capability fingerprint. Its
publication and typed call envelope are checked before commitment. During
execution, it validates the remaining input before an external effect, applies
byte and concurrency bounds, and returns the common outcome that matches what
its boundary can prove.

An in-process UI reads bounded Runtime projections and submits sourced Events.
An out-of-process UI may use HTTP, WebSocket, or a broker, but its authenticated
source and stable Event identity are checked at admission. Voice input follows
the same ingress rule; speech output, avatar actions, notifications, and device
control are capability adapters with their own authority.

## Deployment

Run the host under an account whose rights match the configured adapters:

- protect the agent directory and backups;
- pass only credentials needed by the selected provider;
- choose local roots and exclusions deliberately;
- review selected packages, MCP servers, peer directories, and child tool
  allowlists;
- set Docker Sandbox policy for command filesystem and network access;
- set host resource limits for Galatea and host-side child processes;
- restrict host egress to configured provider and MCP destinations.

Protocol byte limits protect decoding and retained state. Host and Docker
controls provide physical resource isolation.
