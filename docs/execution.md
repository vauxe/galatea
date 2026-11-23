# Execution

This document specifies Galatea's tools, the OS write sandbox, MCP mounts, lifecycle hooks, and process boundaries. See [Agent core](agent.md) for permission decisions and task scheduling, and [Configuration](configuration.md) for settings syntax.

Text from a model, tool output, file, or package can never grant authority. Configuration defines authority; permission rules and the OS sandbox enforce it.

## Tools

| tool | kind | inline wait | contract |
|---|---|---|---|
| `read` | `Read` | 30 s | `path` (absolute, workspace-relative, or Session file like `tasks/<id>.out`), optional `offset` and `limit`. Strict UTF-8 text up to 20 MiB (default 2,000 numbered lines, 2,000 chars/line), or PNG/JPEG/GIF/WebP images up to 20 MiB prepared and saved as Session files. |
| `edit` | `Edit` | 30 s | `path`, `old_string`, `new_string`, optional `replace_all`. Strict UTF-8 up to 20 MiB; `old_string` must match once unless `replace_all` is true. |
| `write` | `Edit` | 30 s | `path`, `content`. Creates or atomically replaces a file. |
| `shell` | `Sandboxed` | 3 s | `command`, optional `background`, `timeout_ms`, `description`. See [Shell](#shell). |
| `skill` | `Harness` | 30 s | Optional `name`. Lists installed Skills or loads one Skill's instructions (omitted if no valid Skills exist). |
| `mcp__<prefix>__<server_tool>` | `External` | 30 s | Mounted MCP server tool. See [MCP](#mcp). |
| `agent` | `Agent` | none | Spawns a child Session in the background. See [Delegation](agent.md#delegation). |
| `agent_send`, `task_stop` | `Agent`, `Harness` | 10 s | Sends follow-up input to a child or stops a task. See [Delegation](agent.md#delegation). |
| `session_history` | `Harness` | 10 s | Read-only inspection and search across stored Sessions. See [Session history](agent.md#session-history). |
| `ask_user` | `Harness` | none | Opens a user prompt with `question` and up to 6 `options`. See [Questions](agent.md#questions). |

The final tool batch of a model turn uses the inline waits above; earlier batches wait for inline adapters to finish before starting the next batch. Any call that outlives its inline wait continues in the background, streaming output to `tasks/<task>.out` in the Session directory where `read` can inspect it live.

### File tools

File tools run on the host under the backend account and resolve paths relative to the Session's working directory (use `shell` with tools like `rg` or `grep` for search).

- **Symlink and path safety**: Permission checks resolve symlinks, including existing ancestors of new files. A call admitted without prompting fails if its resolved target changes before execution. See [Permissions](agent.md#permissions) for default scopes and protected paths.
- **Stale-file protection**: Each text `read`, `edit`, or `write` records a SHA-256 content fingerprint for that Session. Subsequent `edit` or `write` calls refuse if the file's bytes changed or the path disappeared (timestamp-only updates are allowed; re-read to refresh). First edits to unobserved files proceed normally; close, rewind, and delete clear a Session's fingerprints.
- **Atomic writes and serialization**: Writes to the same resolved path are serialized within a host, flushed to a temporary file in the target directory, and atomically renamed while preserving Unix mode bits (saved outputs in `results/` use the same pattern). External processes can still race between the digest check and rename.
- **Image reads**: Read from one open file handle up to 20 MiB before sRGB decoding and preparation.

## Shell

`shell` runs one command with stdout and stderr combined and stdin closed.

- **Backgrounding**: `background` defaults to `false`. With `background: true`, the call returns a task handle immediately even when later batches follow in the same turn. In the final batch, any command still running after 3 seconds moves to the background and delivers a task notification on exit.
- **Output and timeouts**: Every byte streams to `tasks/<task>.out`; the settled task outcome retains up to 1,000,000 characters plus exit code. Without `timeout_ms`, commands run until completion, `task_stop`, Session close, or host exit. With `timeout_ms`, the process tree is terminated and the result reports the timeout.
- **Interruption and cancellation**: Interrupting the Session stops only the model step and leaves running shell tasks alive. Stopping an already running task via `task_stop`, Session close, or host shutdown terminates its process tree and settles the task as `Unknown` (tasks stopped before starting settle as `Cancelled`).

The agent shell is sandboxed on every supported platform and allowed without prompting except under `Plan` mode or an explicit rule. On Linux and WSL2, each command runs in a fresh PID namespace so killing `bwrap` stops every descendant. On macOS, Galatea terminates the process tree directly; a descendant holding stdout open past the capture deadline produces a note.

## Workspace write sandbox

The host requires `bwrap` on Linux/WSL2 and `/usr/bin/sandbox-exec` on macOS, failing at startup if missing.

| platform | write policy |
|---|---|
| Linux and WSL2 | Bubblewrap creates a PID namespace with `--die-with-parent`, mounts the host filesystem read-only, provides `/dev` and `/proc`, binds the working directory and system temp directory writable, and overlays existing protected paths read-only. |
| macOS | A Seatbelt profile allows writes under the working directory, system temp directory, `/tmp`, `/private/tmp`, and `/dev/null`, and denies writes to protected paths. |

Protected paths are `<GALATEA_HOME>` and `<workdir>/.git/hooks` (after resolving symlinks; on Linux the read-only overlay applies when the path exists at launch). Commands inherit the host environment and network access; enforce resource limits and egress controls at the OS level.

## MCP

`ModelContextProtocol.Core` manages stdio and HTTP transports (Streamable HTTP with legacy SSE fallback).

- **Discovery**: Publishes tools under the mount prefix with unique names and JSON object schemas. Exceeding 256 pages or 4,096 tools closes the client and fails the mount (producing a startup notice if optional, or failing startup if `required: true`).
- **Authority**: Stdio commands run with the host account and inherited environment; HTTP mounts send bearer tokens only to the configured origin. The remote service enforces its own resource access independent of the Session working directory.
- **Reconnection and results**: Dropped connections reconnect and re-initialize on the next call using the startup catalog. Failed or timed-out calls return a tool error without replaying remote effects. Decoded image items up to 20 MiB are prepared and saved like file reads; unsupported media or oversized images appear as text notes.

## Skills

Skills stay in `<GALATEA_HOME>/skills/`. Loading a Skill returns its instructions only and grants no filesystem or execution permission. Any scripts referenced by a Skill run through `shell` under the normal sandbox and permission rules.

## Lifecycle hooks

Hooks configured in `config.json` execute via `/bin/sh -c` in the Session working directory with the host account's permissions and environment (outside the workspace write sandbox).

Each hook receives one UTF-8 JSON object on stdin followed by EOF:

- Common fields: `event`, `session_id`, `workdir`.
- Tool hooks (`pre_tool_use`, `post_tool_use`): add `tool_name` and `tool_input`.
- `PostToolUse`: also adds `outcome` (`kind` and parts/text).
- `Stop`: adds `assistant_text`.

Galatea captures up to 64 KiB of combined output per hook:

- **Exit 0**: Trimmed nonempty output becomes feedback (joined with newlines across hooks).
- **Exit 2**: Supplies a block reason (defaulting to `Blocked by hook.`) and stops further hooks for that event.
- **Other exits, launch errors, or timeouts**: Allow the event to proceed; timeout or cancellation terminates the owned process tree.

See [Agent core](agent.md#lifecycle-hooks) for how the loop applies hook feedback and blocks.

## Subprocess lifetime

- **Sandboxed agent shell (Linux/WSL2)**: Contained by a kernel PID namespace.
- **Terminal `!` commands and stdio MCP servers (Linux/WSL2)**: Run in a dedicated process group via `/usr/bin/setsid` when available. Galatea sends `SIGKILL` to the process group on stop, disposal, or exit of the spawned command process to close pipes held by background descendants.
- **Lifecycle hooks and macOS/fallback processes**: Use process-tree termination (`child.Kill(true)`), which may miss detached descendants that outlived their parent.

## Local clients

All local clients act as the same user (`user` source). Headless scripts call the host in-process; interactive terminals connect over the private Unix socket. Bounded client queues prevent slow or disconnected clients from blocking the host.

Terminal `!` commands are user-initiated actions running locally in the conversation directory under the user's account, with immediate EOF on stdin and separate stdout/stderr pipes. Stopping a running `!` command uses the process-group or process-tree strategy described in [Subprocess lifetime](#subprocess-lifetime).

## Avatar renderer

The optional avatar runs in a helper process under the client account, owning PMX asset loading and GPU resources with no host, provider, or network access. It communicates over a user-private pipe with validated options, scene inputs, and bounded frames. This isolates renderer crashes but is not a security sandbox for untrusted assets. See [Renderer lifecycle](avatar-architecture.md#renderer-lifecycle).

## Boundaries

| adapter | effective boundary |
|---|---|
| `read`, `edit`, `write` | Backend account permissions, gated by permission mode and rules |
| sandboxed `shell` | OS workspace write sandbox |
| lifecycle hooks | User-configured commands under the backend account (unsandboxed) |
| stdio MCP | Configured server command under the backend account (unsandboxed) |
| HTTP MCP | Configured endpoint, TLS, and host egress policy |
| model provider | Selected endpoint, credential principal, TLS, and host egress policy |
| workspace instructions | Nearest Git root, symlink-free reads, and backend account permissions |
| Skills | Installed Skill files under `<GALATEA_HOME>/skills/` |

Timeouts bound waiting, not remote execution, and byte limits bound decoding rather than physical resources. Apply the [deployment checklist](../SECURITY.md#deployment-checklist) to the host account and external services.
