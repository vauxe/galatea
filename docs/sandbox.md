# Sandbox Boundary

Sandboxing is a host execution boundary enforced outside the model tool
interface. Each local execution adapter declares one mode: `managed` when it
enforces the contract below, or `unconfined` otherwise.

`unconfined` execution is an explicit development mode. It is unsuitable for
unattended use.

Permission and confinement answer different questions:

- **permission** says which configured tool Galatea may call and what it may
  disclose;
- **confinement** limits what the resulting process can reach if it behaves
  unexpectedly.

A working directory, normalized path, container command, remote runner, or host
process identity does not by itself prove confinement.

## Unconfined Execution

The implemented local-file adapter and durable-pipe shell
adapter are `unconfined`. Local-file root, exclusion, normalized-path, and
detected-link checks enforce configured permissions only. The shell process
group and child-subreaper worker form a recovery and lifecycle boundary, not a
filesystem, network, IPC, or credential sandbox.

When local tools run with the
[host process identity](layout-and-config.md), their reach is that identity's
reach. Host identity defines permission with broad conflict scope. Confinement
requires a stronger adapter boundary.

Authoritative state protection requires every model-invoked filesystem or
process adapter to exclude the agent directory, runtime state, configuration,
and credentials through every supported alias. The current unconfined adapters
do not provide that guarantee.

The [model-facing local tools](tool-interface.md#local-tools) keep the same
names and schemas across execution adapters.

## Managed Execution

An execution adapter may be called managed only when it:

- validates the complete requested boundary before publishing tools;
- refuses launch when it cannot enforce the requested boundary;
- constrains the full process set, descendants, inherited handles, filesystem
  aliases, local IPC, network reach, and retained resources covered by its
  claim;
- excludes the agent directory, state, configuration, and credentials through
  every supported alias;
- binds the exact boundary and implementation to each tool call;
- bounds launch, interaction, output capture, stop, cleanup, and recovery;
- reports uncertain outcomes and effects that may still run honestly;
- recovers only the same owned resource after interruption.

The adapter refuses every unsupported control. Different adapters may offer
different boundaries while keeping the same model-facing tool schemas.

## Files, Processes, and Services

Path checks validate requests but do not confine symbolic links, hard links,
mounts, or races. A managed adapter enforces reach at the actual filesystem
boundary.

The [`shell` tool](shell.md) and stdio MCP may create process trees. A session
owns only the process set its adapter can identify and control. The Linux shell
worker adopts descendants that detach from its process group, so detachment
alone does not escape lifecycle ownership. Loss of the worker loses that proof;
an interpreter exit alone never settles work the adapter cannot still own.

A [subagent](subagents.md) follows the same rule. Separate directories, process
names, or credentials do not prove that two agents cannot affect the same file,
process, network target, or quota.

HTTP MCP provides an external permission boundary. Managed execution adapters
provide local confinement. URL validation, deadlines, response limits, and
request correlation constrain Galatea's calls; they do not constrain the remote
service or prove its results.

Galatea does not infer protection from a launcher name or report a stronger
boundary than the adapter proves.
