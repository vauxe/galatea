# Process and network boundary

Galatea separates the layer that defines and validates a request from the layer
that can execute it. Core decides which typed transition is valid. Runtime
stores and orders the request and outcome. The App adapter and its execution
environment determine which external resources the call can reach. This
document identifies those authority boundaries; configuration syntax is in
[Layout and configuration](layout-and-config.md).

## Agent activation

The process account owns the selected agent directory. That directory contains
configuration, seed and package material, current state, causal history,
provider evidence, capability arguments and results, content objects, generated
views, and shell-session records. Filesystem permissions protect this material
at rest.

`agent.lock` elects one process to run scheduling and recovery. A configured
peer may use the restricted SQLite inbox to admit one bounded Event while that
process runs. The inbox cannot select Operations for execution, run
capabilities, or change state.

Startup preserves this order:

1. `AgentActivation` selects the agent directory, parses strict configuration,
   resolves limits, validates selected Agent Plugin manifests, and verifies the
   configured Docker Sandbox;
2. Runtime opens the store and validates the exact SQLite schema;
3. Runtime records an `Indeterminate` terminal result for each abandoned
   running model Attempt without calling a provider;
4. App activates Skills, built-in adapters, MCP mounts, and the provider, then
   makes the capability registry immutable for the run;
5. Runtime marks each remaining interrupted capability Attempt
   `Indeterminate`. The Operation can retry or reconcile only when the active
   adapter matches its stored contract, including the fingerprint; otherwise,
   Runtime blocks it.

## Docker Sandbox shell

The production shell uses one pre-created Docker Sandbox. The exact binding and
activation checks are defined in [Layout and configuration](layout-and-config.md#docker-sandbox-and-local-tools).
Shell requests, sessions, and recovery are defined in [Durable shell](shell.md).

Docker Sandbox supplies the command VM, filesystem isolation, process boundary,
and network policy. Galatea supplies durable request identity, pipe capture,
result retention, Attempt deadlines, and reconciliation. A Runtime deadline
does not assert that a sandboxed process stopped. Killing the local exec client
does not prove that the sandboxed command stopped, so that path remains
indeterminate. Docker enforces the effective policy if it changes after
Galatea's pre-launch check.

## Host-side adapters

Other adapters retain their own explicit authority:

| adapter | authority |
|---|---|
| local `open`, `search`, `apply_patch` | configured host root, exclusions, link policy, and process account |
| model provider | configured URL, named credential source, host TLS and egress policy |
| stdio MCP | configured executable and arguments under the host process account |
| Streamable HTTP MCP | configured URL under host TLS and egress policy |
| Skills and plugins | selected instruction and resource files below the agent directory; no executable activation |
| scratch subagent | shared model adapter and selected existing capability subset |
| persistent peer | one configured receiver store and its restricted Event inbox |

A local file patch can change only paths allowed by the configured file-tool
boundary, but the host operating system still controls actual filesystem
permission. A stdio MCP server receives the environment and operating-system
authority of its child process. Selecting its command authorizes that server to
publish tools and receive committed call arguments.

Package and Skill activation reads instructions and resources. It does not
execute package content or grant credentials. Installation and package
selection are host-policy actions applied before the next activation.

## External outcomes

Runtime records a capability Operation and running Attempt before external I/O.
Replay policy reflects the adapter's real boundary:

- repeatable reads may execute again after interruption;
- stable peer and subagent identities make a retry find the existing admitted
  Event or session instead of creating a duplicate;
- file patches, shell control, console replies, and general MCP calls use
  at-most-once behavior;
- the shell adapter reconciles the same durable session and request;
- an external result that cannot be proved becomes `Indeterminate`.

These rules preserve semantic evidence. Operating-system, Docker, provider, and
remote-server controls still own CPU, memory, disk, process count, network
reachability, and physical resource lifetime.

## Extension guidance

A new adapter declares its authority in configuration and incorporates every
behavior-affecting non-secret value into its capability fingerprint. Its
public tool definition and typed call are checked before commitment. During
execution, it validates the remaining input before an external effect, applies
byte and concurrency bounds, and returns the common outcome that matches what
its boundary can prove.

The same rules apply to user interfaces, voice, notifications, and device
control. See [Extension boundaries](../ARCHITECTURE.md#extension-boundaries)
for where each extension belongs.

## Deployment authority

The operating-system account controls host adapters and child processes.
Docker policy controls sandbox commands. Providers and remote MCP servers
control their own resources and effect lifetime. Apply the
[deployment checklist](../SECURITY.md#deployment-checklist) to all three.

Protocol byte limits protect decoding and retained state; they do not provide
physical isolation.

## Related documents

| subject | document |
|---|---|
| vulnerability reporting and deployment checklist | [Security](../SECURITY.md) |
| common capability contract | [Tool interface](tool-interface.md) |
| shell execution and recovery | [Durable shell](shell.md) |
