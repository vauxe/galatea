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
| `shell` | `Sandboxed` | 3 s | `command`, optional `background`, optional `timeout_ms`, optional `description`. See [Shell](#shell). |
| `skill` | `Harness` | 30 s | Optional `name`. Lists installed Skills or returns one Skill's instructions. |
| `mcp__<server>__<tool>` | `External` | 30 s | An MCP server tool. See [MCP](#mcp). |
| `agent`, `agent_send`, `task_stop` | `Agent`, `Harness` | none | Built into the core. See [Delegation](agent.md#delegation). |
| `ask_user` | `Harness` | none | Built into the core. `question` and up to 6 `options`; see [Questions](agent.md#questions). |

File tools act on the host under the backend account. Relative paths resolve against the Session's working directory. Permission checks use the resolved path, including symbolic links in existing ancestors of new files. A file call admitted without a prompt fails if its resolved path changes before execution.
By default, reads inside the working directory, Session storage, or the workspace memory directory and edits inside the working directory proceed without a prompt. Application data and the working directory's `.git/hooks` require separate edit approval under the default policy. See [permissions](agent.md#permissions) for modes and rules.
Search uses `shell` (for example `rg` or `grep`).
An image read uses one open file and accepts up to 20 MiB of input before image preparation.
`edit` and `write` check files the current Session previously read as text or modified with a file adapter. They refuse an observed file whose content changed or whose path disappeared. The check uses a SHA-256 digest of the bytes, including when the size and timestamp match. A timestamp-only change permits the edit. Read the file again to refresh the observation.
File adapters serialize access to the same resolved path within a host. An external program can still change the file between the digest check and the replacement. Each successful text read, edit, or write records a fingerprint for its own Session. A first edit or write can proceed without an observation. Close and rewind discard a Session's observations.
`edit` and `write` flush a temporary file in the resolved target directory and atomically rename it over the target. Replacements preserve existing Unix mode bits. Saved results in the Session's `results/` directory use the same flush and rename pattern.

The final batch of a model turn uses the inline waits above. Earlier batches wait for their inline adapters to finish before starting the next batch. A call that outlives its inline wait continues as a background task. Its output streams to `tasks/<task>.out` in the Session directory, which `read` can open while the task runs.

## Shell

`shell` runs one command with stdout and stderr combined and stdin closed.
Set `background: true` to return the task handle immediately, even when more tool batches follow in the same turn. Completion arrives as a task notification.
`background` defaults to `false`. In the final batch, a command that is still running after three seconds continues in the background.
Interrupt ends the model step and leaves a running shell task to finish and report its result.
The output file receives every byte; the result keeps up to 1,000,000 characters of combined output followed by the exit code.
Without `timeout_ms`, a command runs until it ends or `task_stop`, Session close, or host exit stops it. With `timeout_ms`, the process tree is terminated at the timeout and the result says so.
Cancellation stops the process tree, then reports the task as cancelled.

The agent shell is sandboxed on every supported platform. Permission modes allow it without a prompt except in `Plan` mode or when an ask or deny rule applies.
On Linux and WSL2, each command runs in a fresh PID namespace. When bubblewrap exits or is killed, the kernel stops every process in that namespace. On macOS, Galatea terminates the process tree on cancellation or timeout. A process that keeps the output pipe open past the capture deadline produces a note.

## Workspace write sandbox

The backend requires `bwrap` on Linux and WSL2 and `/usr/bin/sandbox-exec` on macOS. Startup reports an error when the executable is missing.
An unavailable sandbox or failed launch prevents command execution.

| platform | write policy |
|---|---|
| Linux and WSL2 | Bubblewrap creates a PID namespace, requests termination on parent loss, mounts the host filesystem read-only, provides `/dev` and `/proc`, and binds the working directory and the system temporary directory writable. Existing protected paths are overlaid read-only after the writable mounts. |
| macOS | A Seatbelt profile permits writes under the working directory, the system temporary directory, `/tmp`, and `/private/tmp`, plus writes to `/dev/null`. It denies writes to the protected paths. |

Galatea resolves links before constructing the sandbox. Protected paths are the application data directory and `.git/hooks` under the working directory. The Linux read-only bind applies when the protected path exists at launch.
The shell inherits the host environment and network access. Use host controls for resource limits, egress, and access through external services.

## MCP

ModelContextProtocol.Core handles the protocol for stdio and HTTP mounts. HTTP tries Streamable HTTP and falls back to legacy SSE when the server requires it.
Discovery publishes the server's tools under the mount prefix. It accepts unique model-facing names and JSON object schemas and stops after 256 pages or 4,096 tools.
Selecting a stdio command authorizes that process and its inherited environment. An HTTP mount sends its bearer token only to the configured origin.
The service enforces its own resource access, independent of local directory settings. Root and child Sessions can select activated MCP tools.

A dropped connection is replaced and initialized before a later call. The mount keeps its startup catalog.
A failed or timed-out invocation reports a tool error. The remote effect may still have happened, so reconnecting starts only the new invocation.
Image items up to 20 MiB decoded use the same preparation as file reads and attachments, then are saved as Session files. Invalid or oversized images and non-image media and resources appear as text notes.

## Skills

Skills stay in their installed directories. Loading a Skill returns its instructions and grants no filesystem or execution permission.
A Skill's scripts run only through `shell`, under the same rules and backend as any command.

## Lifecycle hooks

Hooks are [commands in user configuration](configuration.md#lifecycle-hooks). Galatea runs each one with `/bin/sh -c` in the Session working directory with the host account's permissions and environment. The workspace write sandbox applies only to agent shell calls.
The command receives one UTF-8 JSON object on stdin followed by EOF. Every object has `event`, `session_id`, and `workdir`. Tool events include `tool_name` and `tool_input`. PostToolUse also includes `outcome`, with its `kind` and any parts or text. Stop includes `assistant_text`.

Galatea retains up to 64 KiB of combined output per command. Exit 0 supplies trimmed feedback, and successive successful hooks join their nonempty output with newlines.
Exit 2 supplies a block reason and ends that event's hook list. A blank reason becomes `Blocked by hook.`
Other exits, launch failures, and timeouts allow the event to continue. Timeout or cancellation stops the owned process tree.
[Agent core](agent.md#lifecycle-hooks) defines which events incorporate feedback and how they handle a block.

## Subprocess lifetime

Linux sandboxed shell calls use the kernel PID namespace to contain descendants.
On Linux and WSL2, terminal commands and stdio MCP servers run in a separate process group when `/usr/bin/setsid` is available. Galatea signals the group on stop, disposal, and parent exit to close pipes held by background descendants.
Lifecycle hooks and the fallback for terminal commands and stdio servers use process-tree termination. That fallback can miss a descendant that has already outlived its parent.

## Local clients

All local clients act for the same user, and the backend records their input with the `user` source.
A headless script host calls its client directly. The background host serves attached clients over a private Unix socket.
Clients have bounded queues; a slow or disconnected client cannot block other clients or the work.

The terminal client's `!` commands are user actions. They run locally in the conversation directory with the user's account permissions, EOF on standard input, and separate output pipes.
The client stops its running command with process-tree termination.

## Avatar renderer

The optional avatar runs in a helper process under the client account. It owns model loading and GPU resources and initializes no host, provider, or client connection.
Its private pipe accepts validated options, scene inputs, and shutdown, and returns bounded frames, metadata, or errors.
This isolates renderer failures; it is not a security sandbox for untrusted assets. [Renderer lifecycle](avatar.md#renderer-lifecycle) defines deadlines and termination.

## Boundaries

| adapter | effective boundary |
|---|---|
| `read`, `edit`, `write` | Backend account permissions, decided by permission mode and rules |
| sandboxed `shell` | OS workspace write sandbox |
| lifecycle hooks | User-configured commands under the backend account |
| stdio MCP | The configured command under the backend account |
| HTTP MCP | The configured endpoint, TLS, and host egress policy |
| model provider | The selected endpoint, credential principal, TLS, and host egress policy |
| workspace instructions | Nearest Git root, direct instruction file reads, and backend account permissions. See [workspace instructions](configuration.md#user-and-workspace-instructions). |
| Skills | Installed Skill files |

An effect is recorded as a running task before it starts. Interrupted effects are not replayed; recovery reports them as unknown.
Timeouts bound a wait or a command; they do not bound a remote operation's lifetime. Byte limits bound decoding and retained output, not physical resources.
Apply the [deployment checklist](../SECURITY.md#deployment-checklist) to the host account and external services.
