# Process and Network Boundary

## Runtime Boundary

Galatea runs with the operating-system identity, filesystem access, process
rights, and network access of its host process. Its application boundary
provides typed validation, byte limits, durable ordering, and explicit
configuration. Operating-system isolation defines the authority available to
configured adapters.

The agent directory should be writable only by the account that runs Galatea.
It contains configuration, seed and skill material, current state, retained
history, provider evidence, tool arguments and results, content objects,
generated views, and durable shell-session state. Filesystem permissions
protect that material at rest.

`agent.lock` elects one process to run the store's owner loop. A configured
peer may use the restricted external inbox to admit one event while that owner
is active. SQLite serializes the inbox transaction with owner-loop commits and
enforces store constraints.

## External Connections

Configured model providers make outbound HTTPS requests to their selected base
URLs. API keys come from named environment variables. ChatGPT providers use the
selected Codex authentication file and session source.

A stdio MCP mount starts the configured executable directly with the configured
argument list. The child inherits the host environment, working process
identity, and available filesystem and network access.

An HTTP MCP mount sends requests to the configured absolute URL. DNS, proxy,
certificate trust, routing, and egress policy come from the host environment.

Selecting an MCP command or URL authorizes that server to provide model-visible
tools and to receive arguments for committed calls. Tool declarations and
results still pass through strict protocol and content validation.

Local `open`, `search`, and `apply_patch` calls use the configured root,
exclusions, and link checks. This is an application path boundary. A successful
patch changes files using the host account's authority.

The durable shell starts the configured executable and command with the host
environment, filesystem, process, and network authority. Its configured root
limits the starting working directory. The command can exercise any authority
the operating system grants it. The supervisor records bounded control and
output state under `store/shell-sessions/`.

Skill files are model instructions and resources loaded from the selected agent
directory. Scratch subagents use the same model and store, with an explicitly
selected tool surface. That selection controls which handlers a child can call;
each selected handler keeps its configured host authority. Persistent peer
messages enter the receiver as authenticated, bounded events.

## Durable Side Effects

Runtime records an operation and running attempt before external I/O. Console
reply, `apply_patch`, durable shell, and MCP handlers use `AtMostOnce`. If a
call ends without a conclusive result, Runtime records uncertainty rather than
issuing the effect again. Recovery-capable shell operations reconcile the same
stable session and request identities.

Local reads, skill reads, state inspection, peer delivery, and subagent control
use `Repeatable`. Reads may run again. Peer and subagent handlers derive stable
event and handle identities so a repeat resolves to exact admission instead of
duplicating the logical request. Model calls are repeatable because their
output does not change agent state until the later validated decision commit.

Runtime deadlines bound how long a runner waits for model and tool adapters.
They preserve control of that runner; operating-system limits still own
CPU, memory, disk, process count, and the lifetime of external resources.

This persistence rule protects the evidence trail. The operating-system
boundary controls what the attempted external process or request can change.

## Deployment Guidance

For unattended operation, run Galatea under an account or container whose
permissions match every configured adapter:

- grant the agent directory only the required filesystem permissions;
- pass only the credential environment variables needed by the selected
  provider;
- grant local roots and exclusions that match the intended file access;
- select only reviewed skill packages and child tool allowlists;
- configure shell interpreters, MCP executables, peers, and URLs that belong to
  the deployment;
- restrict network egress to the selected provider, MCP, shell, and local-tool
  needs;
- apply host resource limits to Galatea and every process it starts;
- protect copies of the agent directory with the same controls as the live
  store.

MCP byte limits protect decoding and retained-content bounds. Host controls set
CPU, memory, process-count, disk, and wall-clock budgets for the complete
process tree.
