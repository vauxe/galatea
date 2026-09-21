# Process and network boundary

This document explains what Galatea's tools can access and what enforces their
permissions. Core validates requests, Runtime records requests and results,
and App adapters execute them. The adapter's process or service determines
which external resources it can reach. Configuration syntax is in
[Layout and configuration](layout-and-config.md).

## Agent activation

The process account owns the default application data directory. That directory contains
configuration, seed and package files, current state, action history,
provider responses, tool arguments and results, content objects, generated
views, and shell-session records. Filesystem permissions protect this material
at rest.

`agent.lock` allows only one process to open the store for scheduling and recovery.

Startup preserves this order:

1. App initializes missing application data, then `AgentActivation` parses configuration,
   resolves limits, validates selected Agent Plugin manifests, and verifies the
   configured Docker Sandbox;
2. Runtime creates the first store or opens and validates the existing SQLite schema;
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
| Skills and plugins | selected instruction and resource files below the application data directory; no executable activation |
| scratch subagent | shared model adapter and selected existing capability subset |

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
- stable subagent identities make a retry find the existing session instead of
  creating a duplicate;
- file patches, shell control, console replies, and general MCP calls use
  at-most-once behavior;
- the shell adapter reconciles the same durable session and request;
- an external result that cannot be proved becomes `Indeterminate`.

These records let Runtime distinguish a known result from an uncertain one.
The operating system, Docker, providers, and remote servers control resource
usage, network access, and how long external processes keep running.

## Extension guidance

A new adapter declares its authority in configuration and incorporates every
behavior-affecting non-secret value into its capability fingerprint. Its
public tool definition and typed call are checked before commitment. During
execution, it validates the remaining input before an external effect, applies
byte and concurrency limits, and uses the common outcome type to report
success, refusal, failure, a retry time, or an unknown result.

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
