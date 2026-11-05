# Process and network boundary

Runtime records work.
App adapters access files, processes, and services.
Configuration supplies authority, and Session bindings can narrow it.
Text from a model, tool, or package cannot expand that authority.

## Agent activation

Application data belongs to the process account.
It includes configuration, optional user instructions, history, provider envelopes, content objects, and shell records.
`agent.lock` allows one scheduler to own the store.

App initializes missing data.
App validates configuration.
Runtime validates the exact [store schema](layout-and-config.md#store-and-backup).
If the schema differs, Runtime refuses the store before it writes runtime records.
After successful validation, Runtime records abandoned running invocations as indeterminate.

The backend fixes configuration and credential sources at startup.
When it authorizes requests, App reads model API-key values.
It activates the provider, selected Skills and plugins, MCP mounts, and any configured sandbox.

Restart suspends unfinished Sessions and Goals until explicit resume.
A failed activation does not reset stored work.

## Local clients

Default launch runs Runtime and its client in one foreground process, with direct operations and no HTTP listener.
Exiting the standalone client stops its Runtime.
`serve` explicitly starts a shared foreground host.
`open` attaches to that host through loopback HTTP; it cannot start a host.
Disconnecting the last attached client leaves the shared host and accepted work running.
Explicit host termination initiates shutdown.

All local clients act for the same user.
The private discovery record supplies a per-instance access key for all Session controls.
The backend records all client input with the `user` source.
Only the store owner publishes or removes discovery.
[Implementation status](status.md#runtime-and-storage) records remaining lifecycle and recovery gaps.

Shared clients have bounded output queues and do not own scheduler lifetime.
Slow or disconnected clients cannot block other clients or task work.

## Avatar renderer

The optional avatar uses a dedicated App helper under the client process account.
The helper owns model loading and GPU resources; it initializes no Runtime, provider, or client connection.
Its private pipe accepts validated avatar options, scene inputs, and shutdown requests.
It returns bounded camera metadata, character frames, or errors.

This boundary isolates renderer failures; it is not a security sandbox for untrusted assets.
The helper retains the account's filesystem permissions and inherited environment.
The client bounds response and cleanup waits; an independent child reader detects client loss during native calls.
[Renderer lifecycle](avatar.md#renderer-lifecycle) defines deadlines, termination behavior, and operating system limits.

## Docker Sandbox shell

Ordinary built-in model workspace reads, searches, edits, and commands use a pre-created Docker Sandbox.
Optional approved host execution is a separate authority path.
The binding, workspace, and policy checks are specified in [configuration](layout-and-config.md#docker-sandbox-and-local-tools).

Docker supplies filesystem, process, and network isolation.
Galatea supplies command handles, durable pipe capture, result retention, and bounded waits.
The host worker owns the local `sbx exec` client.
Killing that client does not prove that its sandbox command stopped.
Such termination remains indeterminate.
See [Durable shell](shell.md).

The Session must select each requested sandbox tool from the activated catalog.
Runtime withholds a call when its admitted or current tool selection excludes that tool.
`view_image` uses the same binding and policy checks as shell.
Its bounded commands use the existing host process owner.
Local file exclusions do not themselves establish a process sandbox policy.

## Approved host commands

`tools.host_execution` enables explicit host command requests; it does not authorize their execution.
Runtime requires the configured reviewer's approval and consumes the matching request before launch.
Model review is the default; user mode requires a linked explicit answer.
Every host request explicitly selects backend account permissions and inherited environment.
Approval does not provide filesystem or network isolation; restricted work remains inside Docker Sandbox.
Additional stdin and EOF require separate approval within the original process scope.
Reviewer file inspections have an independent read-only workspace scope.
The existing process owner handles descendants, cancellation, and cleanup.
[Durable shell](shell.md#host-execution) owns the request and approval contract.

## Host-side adapters

| adapter | effective boundary |
|---|---|
| MCP tool invocation | Shared authorization before invocation; configured process or remote service supplies the actual resource boundary. |
| approved host shell | Single-use approval; backend account permissions and inherited environment, outside Docker. |
| reviewer file inspection | Fixed read-only operations bound to the workspace directory; no extra grants, network, or arbitrary commands. |
| client browsing, attachments, and workspace instructions | configured host root ceiling, exclusions, link checks, and OS permissions |
| retained content tool | shared saved evidence in this store; no filesystem path argument |
| model provider | selected endpoint, credential principal, TLS, and host egress policy |
| stdio MCP | configured command running under the host process account |
| HTTP MCP | configured endpoint, TLS, and host egress policy |
| Skills and plugins | selected package files; activation executes no package content |

Host reads support explicit client operations and instruction preparation; they are not model workspace tools.
Sandbox commands can observe or modify shared files concurrently with external writers.
Version checks and writer coordination belong to the selected command or storage system.

Selecting a stdio MCP command authorizes that process and its inherited environment.
Selected MCP tools are available to root and child Sessions; their services enforce resource access independently of local directory settings.
Plugin manifests do not activate MCP servers or grant credentials.
Interrupted MCP effects remain unknown.
A new authorized query can collect evidence without replacing the original outcome.

Linux stdio MCP and local user commands share a dedicated process owner with stable handles and adopted-child cleanup.
The owner creates its own operating system session and uses a private control pipe restricted to the same user.
Standard streams carry only command data.
Command exit, owner closure, or host loss starts cleanup.

This owner requires Linux 5.4 or later on x64 or arm64, with pidfd support and matching procfs namespace access.
It checks these capabilities before starting the command.
Startup and parent closure each allow five seconds of task waiting; the owner attempts cleanup for four seconds.
These intervals do not bound operating system I/O.
Owner loss or incomplete cleanup remains a failure, even when the command has exited.

## External outcomes

An invocation and its start observation commit before external I/O.
Interrupted external operations are not replayed.
After explicit resume, the model receives retained guidance and tool results.
Further inspection or action requires a new authorized invocation.

Deadlines bound the current wait.
They do not bound an external process's lifetime.
Byte limits bound decoding and retained content.
They do not provide physical isolation.
Apply the [deployment policy](../SECURITY.md#deployment-checklist) to the host account, Docker policy, and external services.
