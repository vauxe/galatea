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
Runtime validates the exact store schema, including its fixed `record_format` value of `2`.
If the schema differs, Runtime refuses the store before it writes runtime records.
After successful validation, Runtime records abandoned running Attempts as indeterminate.

The backend fixes configuration and credential sources at startup.
When it authorizes requests, App reads model API-key values.
It activates the provider, selected Skills and plugins, MCP mounts, and any configured sandbox.

Recovery compares adapter fingerprints before reopening or reconciling Calls.
A failed activation does not reset stored work.

## Local clients

The terminal client, `open`, and `--request` connect to the same socket backend.
If necessary, they start that backend.
`serve` runs it in the foreground.
An automatically started backend detaches from its client and records diagnostics in `host.log`.

Disconnecting the last client does not cancel admitted work.
The idle policy requires no connected client and no work that can progress without new input.
Configured HTTP input keeps the backend running.

All local clients use the same operator identity.
Socket filesystem permissions grant full operator authority, including controls on all Sessions.
Request text cannot choose another identity.
After acquiring store ownership, `serve` sets `clients.socket` to owner read/write on Unix.
Keep the application directory private.

Clients have bounded output queues and do not own scheduler lifetime.
Slow or disconnected clients cannot block other clients or task work.

## HTTP clients

HTTP requires explicit configuration.
The listener uses loopback, including when a local client starts the backend automatically.
A configured bearer token establishes a principal on the `http` channel, with access to configured tools and its own Sessions.
HTTP clients cannot become the operator, inspect another principal's history, or upload server files by path.

Without `tools.local.root`, HTTP Sessions receive notes access.
They receive no local workspace file scope.
App filters notifications by principal and channel.

For remote deployment, a reverse proxy supplies TLS.
HTTP supplies no additional process or filesystem isolation.

## Docker Sandbox shell

The production shell uses a pre-created Docker Sandbox.
The binding, workspace, and policy checks are specified in [configuration](layout-and-config.md#docker-sandbox-and-local-tools).

Docker supplies filesystem, process, and network isolation.
Galatea supplies stable Call identities, durable pipe capture, result retention, deadlines, and reconciliation.
The host worker owns the local `sbx exec` client.
Killing that client does not prove that its sandbox command stopped.
Such termination remains indeterminate.
See [Durable shell](shell.md).

The shell requires the full configured workspace scope.
If a Session has narrower file scopes that the command adapter cannot enforce, the adapter refuses shell execution.
Local file exclusions do not themselves establish a process sandbox policy.

## Host-side adapters

| adapter | effective boundary |
|---|---|
| local file tools | each local Session's working directory by default, any configured root ceiling, exclusions, Session scopes, link checks, and OS permissions |
| model provider | selected endpoint, credential principal, TLS, and host egress policy |
| stdio MCP | configured command running under the host process account |
| HTTP MCP | configured endpoint, TLS, and host egress policy |
| Skills and plugins | selected package files; activation executes no package content |

Local patches coordinate version checks and writes between Galatea calls.
This coordination prevents overlapping Galatea updates from silently overwriting each other.
It does not isolate the paths from changes by unrelated operating system processes.
A multi-file patch can report a partial outcome.

Selecting a stdio MCP command authorizes that process and its inherited environment.
Plugin manifests do not activate MCP servers or grant credentials.
Every general MCP action uses `ReplayPolicy.AtMostOnce`.
The current MCP adapter has no reconciliation function.
If interruption leaves an unknown effect, Runtime requires an authorized resolution.

## External outcomes

A Call and running Attempt commit before external I/O.
Repeatable reads can run again after interruption.
If their effect is unknown, at-most-once actions need external evidence or an authorized resolution.
Shell reconciliation uses the same command and control identities instead of sending new actions.

Deadlines bound the current wait.
They do not bound an external process's lifetime.
Byte limits bound decoding and retained content.
They do not provide physical isolation.
Apply the [deployment policy](../SECURITY.md#deployment-checklist) to the host account, Docker policy, and external services.
