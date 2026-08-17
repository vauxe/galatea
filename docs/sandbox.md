# Sandbox Boundary

Sandboxing is a host execution boundary enforced outside the model tool
interface. The implemented local execution adapters declare `unconfined` mode
in their results. Unattended use requires an external isolation boundary.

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
reach. Host identity defines permission with broad conflict scope. External
operating-system isolation owns confinement.

An external isolation boundary for unattended execution must exclude the agent
directory, runtime state, configuration, and credentials through every alias
available to model-invoked filesystem and process access. The implemented
adapters apply configured roots and exclusions while retaining the host
identity's reach through filesystem aliases, network, IPC, and credentials.

## Files, Processes, and Services

Path checks validate requests. Symbolic links, hard links, mounts, and races
remain within the host identity's reach, so external isolation must enforce the
actual filesystem boundary.

The [`shell` tool](shell.md) and stdio MCP may create process trees. A session
owns only the process set its adapter can identify and control. The Linux shell
worker adopts descendants that detach from its process group, so detachment
alone does not escape lifecycle ownership. Loss of the worker loses that proof;
an interpreter exit alone never settles work the adapter cannot still own.

A [subagent](subagents.md) follows the same rule. Separate directories, process
names, or credentials do not prove that two agents cannot affect the same file,
process, network target, or quota.

HTTP MCP provides an external permission boundary. URL validation, deadlines,
response limits, and request correlation constrain Galatea's calls. The remote
service remains responsible for its own execution and results.

Galatea reports the boundary proved by the active adapter and host isolation.
