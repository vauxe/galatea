# Execution

This document specifies Galatea's tools, the OS write sandbox, MCP mounts, lifecycle hooks, and process boundaries. See [Agent core](agent.md) for permission decisions and task scheduling, and [Configuration](configuration.md) for settings syntax.

Text from a model, tool output, file, or package can never grant authority. Configuration defines authority; permission rules and the OS sandbox enforce it.

## Tools

| tool | kind | inline wait | contract |
|---|---|---|---|
| `read` | `Read` | 30 s | `path` (absolute, workspace-relative, or Session file like `tasks/<id>.out`), optional `offset` and `limit`. Strict UTF-8 text up to 20 MiB (default 2,000 numbered lines, 2,000 chars/line), or PNG/JPEG/GIF/WebP images up to 20 MiB prepared and saved as Session files. |
| `edit` | `Edit` | 30 s | `path`, `old_string`, `new_string`, optional `replace_all`. Strict UTF-8 up to 20 MiB; `old_string` must match once unless `replace_all` is true. |
| `write` | `Edit` | 30 s | `path`, `content`. Creates or atomically replaces a file. |
| `web_fetch` | `ReadWithoutWorkspace` | 30 s | HTTP or HTTPS GET with `url` and optional `max_chars` (1,000–100,000, default 30,000), available to root and child Sessions including `Workspace.None`. See [Web fetch](#web-fetch). |
| `shell` | `Shell` | 3 s | `command`, optional `background`, `timeout_ms`, `description`, root-only `network`, and root-only `unsandboxed` (when `permissions.allow_unsandboxed` is `true`). Records structured `TaskFacts.Shell(exitCode, timedOut)`. See [Shell](#shell). |
| `skill` | `Harness` | 30 s | Optional `name`. Lists available Skills or loads one Skill's instructions. |
| `mcp__<prefix>__<server_tool>` | `External` | 30 s | Mounted MCP server tool. See [MCP](#mcp). |
| `agent_spawn` | `Agent` | inline | Root-only tool (including Group members) that starts a single-level private child Session with `prompt` and optional `instructions`, `context` (`fresh`/`fork`), `workspace` (`readonly`/`worktree`/`none`/`readonly_worktree`), `worktree_id`, `provider`, `model`, `reasoning_effort` (`null` clears inherited effort), `profile`, `tools`, `auto_close` (default `true` for read-only/none, `false` for `worktree`), and `wait` (yields after a successful batch outside isolated print and Group turns), returning `{session_id, worktree_id?, base_commit?, auto_close}` immediately. Replies from every turn arrive as `Source.Peer(PeerOrigin.Session _)`. See [Delegation](agent.md#delegation). |
| `agent_send` | `Agent` | inline | Root-only tool that sends follow-up input to an open direct private child Session with optional `wait` while keeping its owned worktree `Active`. Runs sequentially with `agent_manage`. See [Delegation](agent.md#delegation). |
| `agent_manage` | `Agent` | inline | Root-only tool that manages a direct private child Session (`action`: `stop`, `bind_model` with optional `provider`/`model`/`reasoning_effort` where `null` clears effort, `close`, or `apply` with optional `reclaim`). Closing seals its owned worktree (auto-reclaiming clean zero-change checkouts with no open borrowers); `apply` checks `Edit` permissions and cleanly applies a closed child's `sealed` worktree to the caller's clean writable repository. Runs sequentially with `agent_send`. See [Delegation](agent.md#delegation). |
| `tool_search` | `Harness` | inline | Dynamically offered to root Sessions when more than `HostConfig.deferredMcpThreshold` (default 10) MCP tools are selected. Searches by keyword `query` (up to 512 UTF-8 bytes, 16 distinct terms) or exact `names` (up to 20) and monotonically activates matching MCP tool schemas for subsequent turns. See [MCP](#mcp). |
| `task_stop` | `Harness` | 10 s | Stops a task belonging to the calling Session or its direct children. See [Delegation](agent.md#delegation). |
| `todo` | `Harness` | inline | Replaces the Session's active checklist (`items`: 0–12 `{title, status}` entries). Runs inline in-process. See [Todo checklist](agent.md#todo-checklist). |
| `session_query` | `Harness` | 10 s | Read-only SQL over `sessions`, `messages`, `messages_fts`, `tasks`, and `worktrees` (raw Group tables excluded) with `$session_id`, `$workdir`, `contains_ci`, and `REGEXP`. Each query gets 2 s and returns up to 200 rows within 30,000 characters by default. Load the bundled `galatea-query` Skill for the full column reference and SQL examples. See [SQL examples](agent.md#session-query). |
| `group_post` | `Harness` | 3 s | Built-in tool for an open unmuted Group member to post to its Group with optional `wake` handles, `order` (`parallel` or `serial`), and `wait` terminal yield. See [Group tools](#group-tools). |
| `group_read` | `Harness` | 3 s | Built-in tool for an open unmuted Group member to read its Group's history without advancing `delivered_seq`. See [Group tools](#group-tools). |
| `ask_user` | `Harness` | none | Opens a user prompt with `question` and up to 6 `options`. See [Questions](agent.md#questions). |

The final tool batch of a model turn uses the inline waits above; earlier batches wait for inline adapters to finish before starting the next batch. An already admitted call that outlives its inline wait continues in the background, streaming output to `tasks/<task>.out` in the Session directory where `read` can inspect it live.

### Group tools

Because every Session belongs to at most one Group, the built-in Group tools act directly on the caller's Group with no `target` Group ID or `member_id` parameter:

- **`group_post`**: Available to any open, unmuted Group member (granted dynamically by Group membership rather than `/tools` checkboxes). Takes `message`, optional `wake` (handle list in that Group; omit or pass empty for a note without peer wakes), optional `order` (`"parallel"` default, or `"serial"`), and optional `wait` (default `false`). Commits the message and accepted wakes atomically in `galatea.sqlite`. Consecutive automatic agent-to-agent relays with non-empty `wake` pause once `HostConfig.maxGroupAutoHops` (default 24) is reached—retaining the agent's post, skipping new peer wakes, and posting a system pause notice until a human post or `Continue` resets `groups.agent_hops`. With `wait: true`, any successful post terminates and yields the current turn atomically with batch settlement (handing off any serial chain cleanly even when `wake` is empty). A failed `group_post` never suppresses natural final auto-posting.
- **`group_read`**: Available to any open, unmuted Group member. Use `after` for an exclusive sequence cursor or `seqs` for up to 64 explicit positive sequence numbers, with `limit` 1–64 (default 32). Output is capped at 64 KiB of UTF-8 and never advances the automatic turn-input `delivered_seq` cursor. Continue a truncated forward read using `next_after`.

Group rosters are managed exclusively by users through the Group protocol and editor (`Root` Sessions only). Any Group member can still spawn single-level private helpers with `agent_spawn`. See [Groups](client.md#groups) for explicit dispatch, serial chains, presets, and public reply scope.

### File tools

File tools run on the host under the backend account and resolve paths relative to the Session's working directory (use `shell` with tools like `rg` or `grep` for search).

- **Symlink and path safety**: Permission checks resolve symlinks, including existing ancestors of new files. An admitted call fails if its resolved target changes before execution. See [Permissions](agent.md#permissions) for default scopes and protected paths.
- **Stale-file protection**: Each text `read`, `edit`, or `write` records a SHA-256 content fingerprint for that Session (bounded in memory to 1,024 Sessions and 256 paths per Session by least-recently-used order, never evicting paths or Sessions with active or queued path locks). Subsequent `edit` or `write` calls refuse if the file's bytes changed or the path disappeared (timestamp-only updates are allowed; re-read to refresh). First edits to unobserved files proceed normally; close, rewind, and delete clear a Session's fingerprints.
- **Atomic writes and serialization**: The host serializes writes to the same resolved path. It opens or creates each ancestor relative to a pinned directory descriptor and refuses symlinks during traversal. It stages content in a private temporary file and flushes it before applying the existing permission bits or the directory’s default regular-file permissions. The active-turn gate publishes the file and records its fingerprint together. Galatea then syncs the pinned parent directory when it can open it for reading. The host compares any bounded source bytes while holding only the per-path lock, then rechecks the destination identity, size, and modification and change times in the active-turn gate before rename. Writes by external processes remain subject to filesystem timestamp resolution and can occur between the final check and rename. If parent-directory sync fails after publication, the tool reports that the write was applied with unknown durability.
- **Text reads**: A text page contains up to 24 KiB of UTF-8, including its continuation offset. The host keeps a fingerprint of the full observed file, even when it returns only one page.
- **Image reads**: Read from one open file handle up to 20 MiB before sRGB decoding and preparation.

Successful text writes include a unified diff preview for clients. Patches over 4,096 UTF-8 bytes are retained as Session files; if saving the full patch fails with an I/O or permission error after the workspace file write succeeds, the tool still returns success with the 4 KiB preview and an explanatory text note. Model requests receive the tool's text summary.

## Web fetch

`web_fetch` sends GET requests over HTTP or HTTPS with cookies disabled. It accepts dotted-decimal IPv4 and bracketed IPv6 literals and rejects IPv4-mapped IPv6, scoped, loopback, private, link-local, metadata, and local hostname targets (`.localhost`, `.local`, `.internal`) before connecting. For each approved hop (including redirects), it checks `HttpClient.DefaultProxy` (`IsBypassed` before `GetProxy`). Each new direct connection validates every DNS answer and connects to a validated public IP address. Connections have a five-minute lifetime. The host caches up to eight proxy clients by endpoint and credential identity. Proxied hops route through the single resolved proxy endpoint (preserving proxy credentials, failing on lookup or proxy errors without falling back to direct) while retaining all URL, literal-address, redirect-permission, HTTPS-downgrade, content-type, size, and timeout checks; destination DNS resolution and reachability on proxied hops are enforced by the configured proxy.

It follows up to five redirects and applies URL permission rules to each destination. A change of host or port requires an allow decision, with an exception for same-host upgrades from standard HTTP to standard HTTPS. HTTPS downgrades are blocked. A redirect that matches an ask rule or leaves an explicit allow rule requires approval. In Auto mode, an approved URL can also follow a same-path redirect that keeps its query and may add or remove a trailing slash.

Responses have a 30-second total timeout and a 5 MiB decoded body limit. The tool converts HTML to Markdown and accepts text, JSON, and XML. It refuses binary media and responses with NUL bytes.

## Shell

`shell` runs one command with stdout and stderr combined and stdin closed. It inherits a fixed set of development variables such as `PATH`, locale, and toolchain paths. Galatea removes configured credential variable names from that set. An explicit [`shell.pass_env`](configuration.md#shell-environment) entry passes the current host value inside the OS sandbox only; unsandboxed commands do not receive `shell.pass_env`. Galatea sets `TMPDIR`, `TMP`, and `TEMP` to a per-command private temporary directory removed on launch failure or settlement. Other missing host variables stay absent.

- **Backgrounding**: `background` defaults to `false`. With `background: true`, the call returns a task handle immediately even when later batches follow in the same turn. In the final batch, any command still running after 3 seconds moves to the background and delivers a task notification on exit.
- **Output and timeouts**: The host retains the first 16 MiB of UTF-8 task output in `tasks/<task>.out` and continues draining the pipe after the file fills. A log write failure stops the command and reports the I/O error. The settled task outcome retains up to 1,000,000 characters plus exit code. Without `timeout_ms`, commands run until completion, `task_stop`, Session close, or host exit. With `timeout_ms`, the process tree is terminated and the result reports the timeout.
- **Interruption and cancellation**: Interrupting the Session stops its active step or suspended turn. Background shell tasks continue. Stopping an already running task via `task_stop`, Session close, or host shutdown terminates its process tree and settles the task as `Unknown` (tasks stopped before starting settle as `Cancelled`).

Root commands run offline inside the OS sandbox by default. A root call can set `network: true` and retain the workspace write sandbox, which is an explicit permission boundary. Plan and child shells omit and reject any supplied `network` or `unsandboxed` field, including an explicit `false`. Plan Sessions use the read-only offline shell. Child Sessions use the offline sandbox with read-only or workspace-write access according to their [delegated binding](agent.md#delegation).

When [`permissions.allow_unsandboxed`](configuration.md#permissions) is `true` (the default), the root `shell` schema outside Plan also offers `unsandboxed: true` to run directly as the host user in the Session working directory with no OS sandbox wrapper. An unsandboxed call requires a nonblank `description`, rejects any supplied `network` field (even `false`), and never runs automatically as a fallback after a sandboxed failure. Galatea re-checks `permissions.allow_unsandboxed` right before launch and preserves lifecycle hooks, the 3-second inline wait, live `tasks/<task>.out` streaming, foreground interrupts, background delivery, and `task_stop`. On Linux and WSL2, sandboxed commands run in a fresh PID namespace so killing `bwrap` stops every descendant, while unsandboxed commands require `setsid` and run in a dedicated process group that Galatea terminates on timeout, cancellation, disposal, and leader exit before draining output. On macOS, Galatea terminates the process tree directly and bounds output drain; a descendant holding stdout open past the capture deadline produces a note.

## Workspace write sandbox

The host requires `bwrap` on Linux/WSL2 and `/usr/bin/sandbox-exec` on macOS, failing at startup if missing.

| platform | kernel policy |
|---|---|
| Linux and WSL2 | Galatea resolves `/usr/bin/bwrap` or `/bin/bwrap` and requires an executable whose target and ancestors belong to root or the host user and disallow group and other writes. Bubblewrap mounts the host filesystem read-only, provides private `/dev` and `/proc`, and masks the application data directory. Offline commands use private network and IPC namespaces. The network namespace has its own loopback, and seccomp allows IPv4, IPv6, and route netlink sockets while denying `AF_UNIX` `socket` calls and `io_uring` (anonymous `socketpair` IPC still works). The offline sandbox also covers `/run` when it is outside the work and temp directories. |
| macOS | Seatbelt denies data-directory reads, writes, and Unix socket connections. The offline profile allows loopback IP and Unix sockets in the command's private temporary directory. See [platform limits](status.md#deployment-limits). |

The writable directories are the Session's working directory (when `Dir(_, ReadWrite)` or owned `Worktree(_, ReadWrite)`) and a private temporary directory for that command. Galatea exports its path as `TMPDIR`, `TMP`, and `TEMP` and removes it when the shell settles. `Dir(_, ReadOnly)` and borrowed `Worktree(_, ReadOnly)` shells have no writable directory, and `Workspace.None` Sessions expose no file or shell tools. Managed Git worktrees live in a sibling directory outside `GALATEA_HOME`; both Linux Bubblewrap and macOS Seatbelt mask `<worktreeRoot>` and selectively expose only the caller's own checkout (read-write when owned, read-only when borrowed) plus explicitly authorized read-only descendant or same-Group, same-repository peer worktrees—never exposing the parent repository's `.git` admin directory or unauthorized sibling checkouts. Host Git invocations clear repository hooks, custom content filters (`clean`/`smudge`/`process`), external diff tools, and SSH commands, and scoped worktree removal removes only the target checkout's own admin entry without running repository-wide `worktree prune`. Existing `<workdir>/.git/hooks` (or the worktree `.git` pointer file) stays read-only after symlink resolution. The filesystem outside application data and `<worktreeRoot>` remains readable where the host account has read access.

## MCP

`ModelContextProtocol.Core` manages stdio and HTTP transports (Streamable HTTP with legacy SSE fallback).

- **Discovery and deferred loading**: Publishes tools under the mount prefix with unique names and JSON object schemas. Exceeding 256 pages or 4,096 tools closes the client and fails the mount (producing a startup notice if optional, or failing startup if `required: true`). When a root Session selects more than `HostConfig.deferredMcpThreshold` (default 10) MCP tools, unactivated MCP schemas stay out of `ModelRequest.tools` and the host dynamically offers `tool_search` with a stable server-count summary; calling `tool_search` monotonically persists matched tools in `sessions.activated_tools` (surviving compaction and restart without invalidating frozen instructions while recalculating `/context` token estimates). Direct calls to permitted deferred MCP tools still obey `Permissions.decide`.
- **Authority**: Stdio commands run with the host account. They start with the filtered development environment and receive the host variables explicitly named in their mount's `env`. HTTP mounts send bearer tokens only to the configured origin. The server enforces its own resource access independently of the Session working directory.
- **Reconnection and results**: Dropped connections reconnect and re-initialize on the next call using the mounted catalog, giving the old HTTP session up to one second (within the new call's deadline) to finish its DELETE request. Failed or timed-out calls return a tool error without replaying remote effects. Decoded image items up to 20 MiB are prepared and saved like file reads; unsupported media or oversized images appear as text notes.
- **Reload**: The host mounts additions and replacements before publishing the new catalog and reuses structurally unchanged mounts. Failed required mounts, invalid Skills directories, and conflicting tool names leave the active catalog intact. Shutdown closes any retired mounts still draining after five seconds. See [Loop](agent.md#loop) for the lifetime of adapters from retired mounts.

## Skills

The host bundles four offline Skills: `galatea-guide` (CLI/terminal controls and live Session metadata), `galatea-query` (full five-table SQLite schema, allowed JSON/FTS5/regex/window functions, and concrete `session_query` examples loaded on demand to keep standing instructions compact), `galatea-review` (closing or auto-closing a writer, checking whether its worktree stayed `sealed` or auto-`reclaimed`, mounting a sealed checkout read-only for fresh-context blind review, verifying structured `tasks.facts` shell exit codes, and applying accepted changes via `agent_manage(action="apply")`), and `galatea-race` (parallel Best-of-N one-shot worktree racing with `wait: true` and `auto_close: true`, comparison through `sessions`, `worktrees`, and `tasks`, and controlled integration via `agent_manage(action="apply")`). Call `skill` with no arguments to list available Skills, or with `{"name":"<skill>"}` to load one. User Skills with the same name as a bundled Skill emit a startup or reload notice while the bundled Skill keeps its name.

User Skills live in `<GALATEA_HOME>/skills/` and are rescanned whenever the host reloads the tool catalog. On reload, open root Sessions drop removed tools, Sessions that selected the entire prior root tool set also gain new tools, and the host refreshes their instructions after any active model step. Loading a Skill returns only its instructions and grants no filesystem or execution permission; any scripts a Skill references run through `shell` under the normal sandbox and permission rules.

## Lifecycle hooks

Hooks configured in `config.json` run for root Sessions outside Plan mode via `/bin/sh -c` in the Session working directory with the host account's permissions and environment. App wraps each built-in file, `web_fetch`, shell, Skill, or MCP adapter with `pre_tool_use` and `post_tool_use` from the configuration snapshot at the start of the call. The pre-hook runs after permission admission and can deny execution. The post-hook appends feedback to a successful or failed result. The `stop` hook can request another model step after a natural root turn.

Each hook receives one UTF-8 JSON object on stdin followed by EOF:

- Common fields: `event`, `session_id`, `workdir`.
- Tool hooks (`pre_tool_use`, `post_tool_use`): add `tool_name` and `tool_input`.
- `post_tool_use` also adds `outcome` with a `kind` and any associated `parts` or `text`.
- `stop` adds `assistant_text`.

Galatea captures up to 64 KiB of combined output per hook:

- **Exit 0**: Post-tool hooks return trimmed nonempty feedback, joined with newlines across hooks.
- **Exit 2**: Supplies a block reason (defaulting to `Blocked by hook.`) and stops further hooks for that event.
- **Other hook exits or timeouts**: Allow the event to proceed; timeout or cancellation terminates the owned process tree.

See [Agent core](agent.md#lifecycle-hooks) for how the loop applies hook feedback and blocks.

## Subprocess lifetime

- **Sandboxed agent shell (Linux/WSL2)**: Contained by a kernel PID namespace.
- **Unsandboxed agent shell (Linux/WSL2)**: Runs in a dedicated process group via `/usr/bin/setsid` or `/bin/setsid`. Galatea sends `SIGKILL` to the process group on timeout, cancellation, disposal, and leader exit before draining stdout and stderr.
- **Terminal `!` commands and stdio MCP servers (Linux/WSL2)**: Run in a dedicated process group via `/usr/bin/setsid` when available. Galatea sends `SIGKILL` to the process group on stop, disposal, or exit of the spawned command process to close pipes held by background descendants.
- **Lifecycle hooks (Linux/WSL2)**: Hooks require `/usr/bin/setsid` or `/bin/setsid` for a dedicated process group. A missing launcher blocks the hook event with a diagnostic. Leader exit, timeout, and cancellation terminate the group.
- **macOS/fallback processes**: Use process-tree termination (`child.Kill(true)`), which may miss detached descendants that outlived their parent.

## Local clients

All local clients act as the same user (`user` source). Interactive terminals and print runs connect over the private Unix socket. Bounded client queues prevent slow or disconnected clients from blocking the host.

Terminal `!` commands are user-initiated actions running locally in the conversation directory under the user's account, with immediate EOF on stdin and separate stdout/stderr pipes. Stopping a running `!` command uses the process-group or process-tree strategy described in [Subprocess lifetime](#subprocess-lifetime).

## Avatar renderer

The optional avatar runs in a helper process under the client account, owning PMX asset loading and GPU resources with no host, provider, or network access. It communicates over a user-private pipe with validated options, scene inputs, and bounded frames. This isolates renderer crashes but is not a security sandbox for untrusted assets. See [Renderer lifecycle](avatar-architecture.md#renderer-lifecycle).

## Boundaries

| adapter | effective boundary |
|---|---|
| `read`, `edit`, `write` | Backend account permissions, gated by permission mode and rules |
| `shell` | OS workspace-write or read-only sandbox by default. Roots may request network access inside the sandbox, or `unsandboxed: true` under the backend account when `permissions.allow_unsandboxed` is `true`. |
| `web_fetch` | HTTP/HTTPS GET under URL permission rules (root and child Sessions): direct/bypassed hops validate public DNS answers and connect to public IP addresses; proxied hops delegate destination DNS/reachability to the configured proxy ([Web fetch](#web-fetch)) |
| lifecycle hooks | User-configured commands under the backend account (unsandboxed) |
| stdio MCP | Configured server command under the backend account (unsandboxed) |
| HTTP MCP | Configured endpoint, TLS, and host egress policy |
| model provider | Selected endpoint, credential principal, TLS, and host egress policy |
| workspace instructions | Nearest Git root, symlink-free reads, and backend account permissions |
| Skills | User Skill files under `<GALATEA_HOME>/skills/` (plus the bundled guide) |

Timeouts bound waiting, not remote execution, and byte limits bound decoding rather than physical resources. Apply the [deployment checklist](../SECURITY.md#deployment-checklist) to the host account and external services.
