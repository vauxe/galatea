# Process and network boundary

Runtime records work; App adapters access files, processes, and services.
Configuration supplies authority, and Session bindings can narrow it. Text
from a model, tool, or package cannot expand that authority.

## Agent activation

Application data belongs to the process account. It includes configuration,
optional user instructions, history, provider envelopes, content objects, and
shell records. `agent.lock` allows one scheduler to own the store.

App initializes missing data and validates configuration, opens the exact store
schema, then records abandoned running Attempts as indeterminate. The backend
reads configuration and environment credentials at startup. It activates
the provider, selected Skills and plugins, MCP mounts, and any configured
sandbox. Recovery compares adapter fingerprints before reopening or reconciling
Calls. A failed activation does not reset stored work.

## Local clients

The terminal client, `open`, and `--request` connect to the same socket backend
and start it when needed. `serve` runs it in the foreground. An automatically
started backend detaches from its client and records diagnostics in `host.log`.
Disconnecting the last client does not cancel admitted work. Its idle policy
waits until no client is connected and no work can progress without new input;
configured HTTP input keeps it running. All local clients use the same operator
identity. Socket filesystem permissions grant full operator authority, including
controls on all Sessions; request text cannot choose another identity. `serve` sets `clients.socket` to
owner read/write on Unix after acquiring store ownership. Keep the application
directory private. Clients have bounded output queues and do not own scheduler
lifetime. Slow or disconnected clients cannot block other clients or task work.

## HTTP clients

HTTP is opt-in and listens on loopback, including when a local client starts the
backend automatically. A configured bearer token establishes a principal on
the `http` channel, with access to configured tools and its own
Sessions. HTTP clients cannot become the operator, inspect another principal's
history, or upload server files by path. Without `tools.local.root`, they can
access notes but receive no local workspace file scope. Notifications are
filtered by principal and channel. A reverse proxy supplies TLS for remote deployment; HTTP supplies
no additional process or filesystem isolation.

## Docker Sandbox shell

The production shell uses a pre-created Docker Sandbox. The binding, workspace,
and policy checks are specified in [configuration](layout-and-config.md#docker-sandbox-and-local-tools).

Docker supplies filesystem, process, and network isolation. Galatea supplies
stable Call identities, durable pipe capture, result retention, deadlines, and
reconciliation. The host worker owns the local `sbx exec` client. Killing that
client does not prove that its sandbox command stopped; such termination stays
indeterminate. See [Durable shell](shell.md).

The shell requires the full configured workspace scope. It is refused when a
Session has narrower file scopes that the command adapter cannot enforce.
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
This prevents their overlapping updates from silently overwriting each other;
it is not OS isolation against unrelated processes modifying the same paths.
A multi-file patch can report a partial outcome.

Selecting a stdio MCP command authorizes that process and its inherited
environment. Plugin manifests do not activate MCP servers or grant credentials.
Every general MCP action uses at-most-once recovery unless its configured
adapter can prove a stronger contract.

## External outcomes

A Call and running Attempt commit before external I/O. Repeatable reads can
run again after interruption. At-most-once actions need external evidence or
an authorized resolution when their effect is unknown. Shell reconciliation
uses the same command and control identities instead of sending new actions.

Deadlines bound the current wait, not the lifetime of an external process.
Byte limits bound decoding and retained content; they do not provide physical
isolation. Apply the [deployment policy](../SECURITY.md#deployment-checklist)
to the host account, Docker policy, and external services.
