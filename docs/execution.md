# Execution

This document defines the agent's tools and the process and network boundaries they run in.
[Agent core](agent.md) defines how calls are decided, recorded, and run as tasks; [Configuration](configuration.md) defines the settings named here.
Text from a model, tool, file, or package cannot expand authority. Configuration supplies it; permission rules and the shell backend enforce it.

## Tools

| tool | kind | inline wait | contract |
|---|---|---|---|
| `read` | `Read` | 30 s | `path` (absolute, relative to the working directory, or a Session file such as `tasks/<id>.out`), optional `offset` and `limit` in lines. Reads strict UTF-8 text files up to 20 MiB. Returns 2,000 numbered lines by default. Each line is truncated after 2,000 characters. PNG, JPEG, GIF, and WebP files up to 20 MiB are prepared and saved in the Session, and the tool returns a reference to the saved image. |
| `edit` | `Edit` | 30 s | `path`, `old_string`, `new_string`, optional `replace_all`. `old_string` must occur exactly once unless `replace_all` is true. Strict UTF-8 text only, up to 20 MiB. |
| `write` | `Edit` | 30 s | `path`, `content`. Creates or replaces the file. |
| `shell` | `Execute` or `Sandboxed` | 10 s | `command`, optional `timeout_ms`, optional `description`. See [Shell](#shell). |
| `skill` | `Harness` | 30 s | Optional `name`. Lists installed Skills or returns one Skill's instructions. |
| `mcp__<server>__<tool>` | `External` | 30 s | An MCP server tool. See [MCP](#mcp). |
| `agent`, `agent_send`, `task_stop` | `Agent`, `Harness` | none | Built into the core. See [Delegation](agent.md#delegation). |
| `ask_user` | `Harness` | none | Built into the core. `question` and up to 6 `options`; see [Questions](agent.md#questions). |

File tools act on the host filesystem with the backend account's permissions, whichever shell backend is configured.
Relative paths resolve against the Session's working directory; a working directory is not a permission boundary.
Reads inside the working directory or the Session's own directory need no prompt; other paths follow the permission mode and rules.
Search uses `shell` (for example `rg` or `grep`).
An image read uses one open file and accepts up to 20 MiB of input before image preparation.

A call that outlives its inline wait continues as a background task. Its output streams to `tasks/<task>.out` in the Session directory, which `read` can open while the task runs.

## Shell

`shell` runs one command with stdout and stderr combined and stdin closed.
The output file receives every byte; the result keeps up to 1,000,000 characters of combined output followed by the exit code.
Without `timeout_ms`, a command runs until it ends or `task_stop`, Session close, or host exit stops it. With `timeout_ms`, the process tree is terminated at the timeout and the result says so.
Cancellation stops the process tree, then reports the task as cancelled.

| backend | when | launch | kind |
|---|---|---|---|
| host | no `sandbox` configured | `bash -c <command>` (the platform command shell on Windows) in the working directory | `Execute` |
| Docker Sandbox | `sandbox` configured | `sbx exec -i --workdir <cwd> <sandbox> /bin/sh -c <command>` | `Sandboxed` |

Host commands run with the backend account's permissions and inherited environment. Permission rules decide whether each one runs.
Sandboxed commands run without a prompt except in `Plan` mode or under a deny or ask rule, because the sandbox bounds their effects.
A sandbox failure never falls back to the host.

On Linux and Android, commands run in the operating-system session created by the [process owner](#process-owner).
macOS and Windows start a plain child process and end it by terminating its process tree, without containing descendants that leave the tree.
A background process that keeps the output pipe open ends capture with a note.

## Docker Sandbox

`sandbox` binds one pre-created sandbox; Galatea does not create it. Activation runs `sbx version`, `sbx ls --json`, and `sbx policy ls <name> --json`.
The name must match exactly one row whose agent is `shell`, whose status is nonblank, and whose mounted workspace equals the configured workspace.
Neither path may contain links, and the workspace must not overlap the application data directory. The binding keeps the CLI path, name, workspace, and a digest of the policy.
Before each launch, the policy digest is checked again; a changed policy refuses the launch but does not stop commands already running.
From WSL, `cli` can name a Windows `sbx.exe`; workspace paths stay Linux paths.

Docker's microVM enforces mounts and network rules; Galatea adds no second command sandbox.
All Sessions of a backend share its sandbox. For tasks that need different authority, use separate application data directories and sandboxes.
Configure mounts and destinations before starting the backend, for example a writable project and read-only references:

```sh
sbx create --name task-sandbox shell /work/project /srv/reference:ro
```

See Docker's [workspace options](https://docs.docker.com/ai/sandboxes/usage/#multiple-workspaces) and [policy reference](https://docs.docker.com/reference/cli/sbx/policy/).
Keep backend programs, application data, and credentials outside writable mounts.
To change resources, stop the work, verify that sandbox commands have ended (stopping the local `sbx` client does not establish that), reconfigure the sandbox, and restart the backend.

## MCP

Each configured mount is a stdio command or an HTTP endpoint. Discovery publishes the server's tools under the mount prefix.
Selecting a stdio command authorizes that process and its inherited environment; an HTTP mount reaches its endpoint with the configured bearer token.
The service enforces its own resource access, independent of local directory settings. Root and child Sessions can select activated MCP tools.
The mount completes initialization before sharing a replacement connection with tool calls.
HTTP session expiry triggers initialization before a later call, while the original discovery catalog stays in use.
Interrupted MCP effects remain unknown; a later query is a new call.
Decoded image and audio items are limited to 20 MiB each.
Image items use the same preparation as file reads and attachments.

## Skills and plugins

Skills stay in their installed directories. Loading a Skill returns its instructions and grants no filesystem or execution permission.
A Skill's scripts run only through `shell`, under the same rules and backend as any command.
Plugin activation executes no package content and activates no MCP server.

## Process owner

On Linux, stdio MCP servers, shell commands, and the terminal client's local commands run under a dedicated owner process with stable handles and adopted-child cleanup.
The owner starts its own operating-system session and uses a private control pipe restricted to the same user; standard streams carry only command data.
Command exit, owner closure, or host loss starts cleanup.
The owner requires Linux 5.4 or later on x64 or arm64 with pidfd support and matching procfs namespace access, and checks them before starting a command.
Parent closure waits 3.5 seconds and descendant cleanup 3 seconds. These intervals do not bound operating-system I/O.
Owner loss or incomplete cleanup is reported as a failure even when the command exited.

## Local clients

All local clients act for the same user, and the backend records their input with the `user` source.
A headless script host calls its client directly. The background host accepts attached clients over loopback HTTP with the per-instance access key from its private registry record.
Clients have bounded queues; a slow or disconnected client cannot block other clients or the work.

The terminal client's `!` commands run locally under the user's account in the conversation directory, outside any Docker Sandbox, and the client owns their lifetime.
On Windows, the command starts inside a Job Object with separate anonymous output pipes and EOF on standard input.
Disposal stops the job and waits up to 3.5 seconds for command exit.

## Avatar renderer

The optional avatar runs in a helper process under the client account. It owns model loading and GPU resources and initializes no host, provider, or client connection.
Its private pipe accepts validated options, scene inputs, and shutdown, and returns bounded frames, metadata, or errors.
This isolates renderer failures; it is not a security sandbox for untrusted assets. [Renderer lifecycle](avatar.md#renderer-lifecycle) defines deadlines and termination.

## Boundaries

| adapter | effective boundary |
|---|---|
| `read`, `edit`, `write` | Backend account permissions, decided by permission mode and rules |
| host `shell` | Backend account permissions and inherited environment, decided by permission mode and rules |
| sandboxed `shell` | Docker Sandbox mounts and network policy |
| stdio MCP | The configured command under the backend account |
| HTTP MCP | The configured endpoint, TLS, and host egress policy |
| model provider | The selected endpoint, credential principal, TLS, and host egress policy |
| client browsing and workspace instructions | `tools.local.root`, exclusions, link checks, and OS permissions |
| Skills and plugins | Selected package files; activation runs no package content |

An effect is recorded as a running task before it starts. Interrupted effects are not replayed; recovery reports them as unknown.
Timeouts bound a wait or a command; they do not bound a remote operation's lifetime. Byte limits bound decoding and retained output, not physical resources.
Apply the [deployment checklist](../SECURITY.md#deployment-checklist) to the host account, Docker policy, and external services.
