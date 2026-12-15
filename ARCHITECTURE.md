# Galatea Architecture

Authoritative design and implementation reference for Galatea — a single-user F#/.NET 11 NativeAOT coding agent harness for Linux, WSL2, and macOS.

## 1. Design Principles

Galatea is built around three operational axioms:

1. **Single-user local tool**: no multi-tenant isolation, database servers, or distributed consensus.
2. **Pure iterative agent loop**: `Galatea.Core` separates pure history/context/loop semantics from all I/O, providers, tools, transport, and UI.
3. **High default autonomy with minimal accidental complexity**: both root and sub-agents get full development capabilities by default, guarded by canonical static hard-blocks, a read-only LLM `SafetyReview` (`Auto`), post-hook SHA-256 anti-TOCTOU verification, and clean credential isolation. Hostile or untrusted repositories should be isolated in real OS containers (Docker/Podman/devcontainer) rather than bespoke OS sandboxes.

## 2. Execution Topology and Thin HTTP+SSE Server

```text
Clients (all consume the same EngineClient record)
├── Interactive TUI + optional 2D Companion / 3D Avatar backdrop (local server, --remote, or --no-daemon)
├── Headless CLI (`galatea -p` routes through server when alive on the target session, else direct Engine)
└── Background & automation CLI (`--bg`, `attach`, `agents`, `logs`, `stop`, `schedules`, HTTP+SSE clients)
                         │
                         │ HTTP/1.1 + JSON + SSE (Kestrel SlimBuilder, reflection-free handlers)
                         ▼
galatea server (`Galatea.Server`, exclusive server.lock)
├── Atomic 0600 Unix socket (`server.sock` via ListenHandle; /tmp fallback if path > 100 UTF-8 bytes)
├── Optional Bearer-only loopback TCP (`--listen 127.0.0.1:<port>` or `[::1]:<port>`)
├── Scheduler.fs (single-flight user-owned `schedules.json` cron & one-shot timers)
└── Galatea.Engine (sessions, providers, tools, processes, sub-agent trees, blackboard, SafetyReview)
    └── Galatea.Core (pure Event/History/Context/Loop semantics, zero I/O, zero NuGet deps)
```

### HTTP+SSE API (`src/Galatea.Server/Host.fs`)

| Endpoint | Purpose |
|---|---|
| `GET /v1/health`, `GET /v1/models` | Protocol version (`2`), `binaryHash`, active session count, draining state, `hasTcpListener`, configured models |
| `POST /v1/shutdown?ifIdle=true` | Graceful shutdown; `ifIdle=true` atomically drains under the registry lock and returns `409 Conflict` if any session is active |
| `GET /v1/sessions`, `POST /v1/sessions`, `DELETE /v1/sessions/{id}` | List root sessions, create session (stripping client env over TCP), or stop and cascade-delete root + children + `shared/` + clean worktrees |
| `GET /v1/sessions/{id}/history?afterSeq=N` | Live snapshot (`meta`, `status`, `activeRunId`, `pendingApprovals`, `activeChildren`, `activeProcs`, `latestNote`, `snapshotSeq`) + `activePath` entries after `N` |
| `GET /v1/sessions/{id}/board?afterSeq=N` | Active session blackboard posts after `N` |
| `GET /v1/sessions/{id}/runs/{runId}` | Run state (`Running`, `Completed` with outcome and token spend, or `Unknown`) |
| `POST /v1/sessions/{id}/command` | Dispatches `SessionCommand` (`UserInput`, `NoticeInput`, `Print`, `BoardPost`, `Steer`, `Approve`, `Cancel`, `CancelRun`, `KillProc`, `Compact`, `Rewind`, `Fork`, `Rename`, `UpdateSettings`, `Btw`). `Steer` and `Cancel` also accept a child session ID directly |
| `POST /v1/sessions/{id}/media`, `GET /v1/sessions/{id}/media/{fileId}` | Validated image upload/download (unsettled image window capped at 16 MiB across `Event.Input` and `Event.ToolResult`) |
| `GET /v1/sessions/{id}/events?afterSeq=N` | Lock-minimal snapshot-then-SSE fan-out with coalesced `(runId, agentId, agentName)` `Delta` buffering and lossless lifecycle/history events (`MetadataChanged`, `ChildrenChanged`, `ProcsChanged`, `ToolEvent`, `EntryCommitted`, `BoardPosted`, `ApprovalRequired`/`Resolved`, `StatusChanged`, `Completed(RunResult)`) |
| `GET/POST/DELETE /v1/schedules`, `POST /v1/schedules/{id}/run` | Manage and manually trigger user-owned schedules |

Key server invariants:
- **Socket security & `SUN_PATH` safety**: binds a temp socket inside a `0700` directory, sets `0600`, `listen()`, atomically renames to `server.sock`, and hands the descriptor to Kestrel via `ListenHandle`. When `GALATEA_HOME/server.sock` exceeds 100 UTF-8 bytes, it falls back to `$XDG_RUNTIME_DIR/galatea-<uid>-<hash>/server.sock` (when private and short enough) or `/tmp/galatea-<uid>-<hash>/server.sock`. Clients verify UID and `0600` mode before connecting.
- **Bearer-only loopback TCP**: `--listen` persists a 256-bit random token atomically with mode `0600` (`server.token` or `--token-file`), checks `Authorization: Bearer` with `CryptographicOperations.FixedTimeEquals`, enforces an exact `Host` literal match, never issues cookies, and refuses non-loopback binds. Non-loopback `--remote` URLs require HTTPS.
- **Single-flight scheduler**: loads strictly user-owned `schedules.json`, enforces single-flight per schedule ID, skips missed ticks after restart/sleep, atomically disarms one-shot entries before launching, defaults writable Git runs to `worktree = true`, and expires unattended approvals.

## 3. Storage, Atomicity, and Crash Recovery

All state lives under a single `0700` root (`~/.galatea/`, overridable via `GALATEA_HOME`):

```text
~/.galatea/
├── config.json                  # 0600 providers, models, reviewModel, autonomy, hooks, MCP, concurrency caps
├── tui.json                     # 0600 TUI preferences (theme, avatar/companion, shell-share default)
├── schedules.json               # User-owned cron and one-shot schedules
├── AGENTS.md                    # Optional cross-project user instructions
├── server.lock / server.sock    # Exclusive daemon lock and 0600 Unix socket
├── server.token                 # Optional 0600 Bearer token for --listen loopback TCP
├── keys/                        # Optional 0600 API key files
├── chatgpt/                     # 0600 ChatGPT OAuth registrations, refresh locks, and pre-send journals
├── sessions/<session-id>/       # Identical layout for root and child sessions
│   ├── meta.json                # Atomic-replace metadata (role, parentId, childName, title, cwd, addDirs, model, autonomy, worktree)
│   ├── history.jsonl            # Append-only event log (sole authoritative history)
│   ├── board.jsonl              # Root-only persistent session blackboard (0600, O_NOFOLLOW)
│   ├── lock                     # Non-blocking CLOEXEC flock (never unlinked while session exists)
│   └── files/                   # Immutable tool spillovers, images, process logs, review.log
├── memory/                      # user.md + projects/<git-common-dir-hash>.md (<= 8 KiB each)
├── agents/<name>.md             # User role templates (reflection-free frontmatter + prompt)
├── skills/<name>/SKILL.md       # User skill bundles
├── themes/<id>.json             # Optional VS Code color themes
├── companions/<id>/             # Optional 2D companion packs
├── shared/<root-id>/            # Root-run handoff scratchpad ($GALATEA_SHARED)
└── worktrees/<id>/              # Plain `git worktree add` checkouts (`galatea/<name>-<short-id>`)
```

Recovery invariants (`src/Galatea.Engine/Journal.fs`):
1. **Atomic replace**: `meta.json`, `config.json`, `schedules.json`, `memory/*.md`, `chatgpt/*.json`, and workspace `edit` write a same-directory temp file and rename atomically (`0600` via `UnixCreateMode` for private files).
2. **Single-writer JSONL**: `history.jsonl` and `board.jsonl` are opened with `O_NOFOLLOW` under `flock` (explicitly unlocked via `flock LOCK_UN` before close to prevent `fork()`-inherited lease holds). Only the lock-holding writer truncates an unterminated or NUL-padded trailing line on open; corruption in any terminated line fails loudly.
3. **Object before pointer**: `files/<id>` is published atomically before the referencing JSONL entry is appended.
4. **Idempotent pairing repair**: `Event.ModelTurn(ToolCalls)` persists before tool execution. On open and on cancel/`kill`, `History.repair` appends synthetic `[Interrupted]` error `ToolResult` entries for any unpaired calls — never auto-replaying side effects.
5. **Immutable history with `Rewind` and `Fork`**: `Rewind(toSeq)` validates a settled boundary on `activePath` (or `0` to reset), appends `Event.Rewind`, and rebuilds the active `board.jsonl` projection from history. The journal reads legacy board rewind markers and writes new rewinds only to history. `Fork` copies `activePath` up to a settled cutpoint, remaps `Compaction.uptoSeq`, copies/links pre-cutpoint `files/`, and reconciles active `board.jsonl` posts. `latestNote` is projected purely from succeeded `note` calls on `activePath` after the latest compaction (no shadow `note.md`).

## 4. Core Execution Model (`Galatea.Core`)

`Galatea.Core` has zero I/O and zero package references outside `FSharp.Core`:
- **5 `Event` cases**: `Input`, `ModelTurn`, `ToolResult`, `Compaction`, `Rewind`.
- **Pure projections**: `History.activePath` folds `Rewind` entries in O(N); `History.repair` detects unpaired tail calls and validates settled cutpoints; `Context.project` builds `{ systemPrefix; summary; messages }` with scoped `Opaque(ReplayScope, payload)` replay.
- **Iterative driver (`Loop.run`)**: repairs history, enforces `maxSteps` and budget status, drains queued inputs, runs prefix-reusing proactive compaction (`summarize` with `tool_choice: "none"`) when estimates exceed `compactAtTokens`, invokes `infer` with reactive `ContextLimit` fallback, executes contiguous `Parallel`/`Serial` tool slices (cancelling and awaiting siblings on `NeedsUser` or cancellation and persisting synthetic results for unstarted slices), runs a doom-loop check after 3 identical consecutive failures, and performs a final `drainInputs` check before returning `Outcome.Finished`.

## 5. Standing Tools, Processes, Providers, and Extensions (`Galatea.Engine`)

### Tools (`src/Galatea.Engine/Tools.fs`)

| Tool | Dispatch | Scope and contract |
|---|---|---|
| `read` | `Parallel` | `list`, `text`, `search` (`NonBacktracking`), `output` (spillover), and `image` using component-wise `O_NOFOLLOW` directory traversal |
| `edit` | `Serial` | `create`, `replace` (single or atomic non-overlapping batch `edits`), `delete` with `O_NOFOLLOW` parent `dirfd`, per-canonical-path lock, BOM/CRLF/mode preservation, and unified diff |
| `shell` | `Serial` | Per-agent `ProcessTable` (`exec`, `send`, `wait`, `kill`) supporting pipe and interactive PTY sessions |
| `board` | `Serial` | `read(after_seq)`, `peers`, `post(text, mentions)` on the root session's persistent `board.jsonl` |
| `agent` | `Serial` | Per-parent `.NET Task` tree (`spawn`, `send`, `wait(Any \| All)`, `kill`), depth-capped at `maxDepth = 2` |
| `note` | `Serial` | Single-argument working note (`<= 4 KiB`) projected from `history.jsonl` |
| `memory` | `Serial` | Root-only `read` / `update` on `user.md` and `projects/<id>.md` (`<= 8 KiB`, SHA-256 conflict check) |
| `ask_user` | `Serial` | Root-only interactive prompt (`NeedsUser` / exit 2 in `-p`) |
| `web_fetch` | `Parallel` | HTTP/HTTPS fetch with `UseProxy = false`, `UseCookies = false`, manual redirect validation, and global-unicast IP allowlist in `ConnectCallback` |
| `tool_search` / `mcp__*` | `Serial` | Lazy-started user-configured stdio and Streamable-HTTP MCP servers (`ModelContextProtocol.Core`, root-shared concurrent `McpManager`, frozen per-session schemas) |

### Process Execution (`src/Galatea.Engine/Process.fs`, `src/Galatea.Engine/native/galatea_spawn.c`)

- Async-signal-safe C11 spawn shim resets signal dispositions (including `SIGPIPE`) and `sigprocmask`, creates process groups/sessions (`setsid`/`setpgid`, `TIOCSCTTY` for PTYs), sets `PR_SET_PDEATHSIG` + parent-PID check on Linux, closes inherited FDs without post-`fork` allocation (`close_range` on Linux; `/dev/fd` scan on macOS), and reports `execve` errno over a `CLOEXEC` pipe.
- Dedicated persistent spawner threads (4–16) backed by an unbounded channel keep `PR_SET_PDEATHSIG` stable across `.NET` thread-pool churn.
- A sharded POSIX `poll()` exit reactor (2–8 shards using Linux `pidfd_open` and macOS `SIGCHLD` wakeup) reaps exited processes asynchronously without per-child polling loops; `UnixFileStatus.raiseOpenFileLimit` lifts soft `RLIMIT_NOFILE` on startup.

### Providers, Catalog, and Hooks

- **Providers (`src/Galatea.Engine/Providers/`)**: OpenAI Responses, ChatGPT subscription OAuth (`ChatGptAuth.fs`: SIWC + PKCE + JWKS + `0600` pre-send refresh journal under `flock`), OpenAI-Compat (`ChatCompletions`), Anthropic Messages, and Gemini. Shared HTTP/2 multi-connection handler (`EnableMultipleHttp2Connections = true`, `AllowAutoRedirect = false`, `UseCookies = false`), `--fallback-model`, transient `429`/`5xx` backoff releasing the inference semaphore during sleep, and outer `--json-schema` validation with up to 1 tool-free correction turn.
- **Catalog (`Catalog.fs`)**: reflection-free frontmatter loader for `agents/<name>.md` and `skills/<name>/SKILL.md` with a 2-second TTL cache. Repo `.galatea/` entries never shadow user names, never set `model`, and can only tighten restrictions.
- **Hooks (`Hooks.fs`)**: user-only `pre_tool_use` and `post_tool_use` commands run with the server's clean `PATH` and non-secret env allowlist (15 s timeout, 64 KiB cap). Any non-zero exit, timeout, or spawn failure fails closed on `pre_tool_use`.

## 6. Multi-Agent Tree and Persistent Blackboard

- **Task tree (`src/Galatea.Engine/Agents.fs`)**: parents own private `activeRuns` and persistent `knownChildren` hydrated from child `meta.json` files. Idle children hold zero memory, zero `flock`, and zero open FDs (child `history.jsonl` opens on demand during writes and closes asynchronously on teardown). `spawn` enforces monotonic privilege attenuation (`readonly` and `autonomy`) and supports `context = Fresh | Fork` and native `worktree = true` (created outside the parent's `changes` lock; zero-diff worktrees auto-clean on `kill`/close while dirty/committed worktrees are preserved).
- **Session blackboard (`sessions/<rootId>/board.jsonl`)**: enables lateral peer-to-peer coordination without replacing parent-child ownership. Agents and the user post messages with explicit `@name` or `@all` mentions (`board` tool, `POST /v1/sessions/{id}/command`, or TUI `/board`). Writes serialize asynchronously via a dedicated `boardSerial` queue outside `Session.order`/`Session.gate`, maintain an in-memory rolling 1,024-post window on `SessionWriter`, and deliver mention notices directly into running targets' steer channels.

## 7. Safety Review and Autonomy (`src/Galatea.Engine/SafetyReview.fs`)

All three autonomy levels (`Auto` by default, `Ask`, and `Full`) enforce `--add-dir --ro` for `edit` targets and `shell.exec` working directories, including symlink aliases. This check does not analyze writes in shell commands. Under `Auto`, every non-fast-path action executes a 4-stage pipeline:

1. **Stage 1 — Canonical static hard-block**: resolves paths against runtime `HOME`, `XDG_CONFIG_HOME`, and `GALATEA_HOME` before any fast path (`read`, `edit`, `safeCommands`, `shell`, `agent.spawn`, `board`). Protects both `GALATEA_HOME` and the default `~/.galatea`. Only the active home permits exceptions for `shared/`, `worktrees/`, and scoped reads of skills and session files. Always escalates host credentials, `.git/hooks`, `.git/config`, shell startup/persistence files, system roots, and destructive root/home wipes. Host-side `git` helpers always pass `--no-pager -c core.hooksPath=/dev/null -c core.fsmonitor=false -c core.sshCommand=false`.
2. **Stage 2 — Read-only LLM `SafetyReview`**: runs an ephemeral `Loop.run` on `config.reviewModel` (or active model) with its own `reviewConcurrency` semaphore, capped at 4 read-only inspections (`<= 16 KiB` each, hard-denying Stage 1 paths and `.env`/`*.pem`/`*.key`), grounded strictly in root `InputSource.User` intent (never tainted by `InputSource.Notice` from sub-agents, hooks, `!cmd`, or repo skills), root-tree modified files, `git status` dirty files (cached single-flight), and `shell.send` recent I/O context.
3. **Stage 3 — Post-hook SHA-256 + canonical anti-TOCTOU**: after `pre_tool_use` hooks finish, re-resolves every file inspected in Stage 2 via `O_NOFOLLOW` and verifies canonical path and SHA-256 are unchanged; any mismatch escalates to `AskUser`.
4. **Stage 4 — Fail-closed verdict & audit**: `Allow` executes, `Deny` refuses immediately, and `AskUser` (or any timeout/parse/provider error) suspends on a unique `ApprovalId` in interactive mode or settles as `NeedsUser` / child refusal in `-p`. Every verdict appends to `sessions/<id>/files/review.log`.

## 8. Concurrency and Scale

- **No artificial ceilings**: `maxConcurrentInfer` defaults to `64` and `reviewConcurrency` defaults to `16` (both configurable in `config.json`); there are no hardcoded limits on concurrent children, per-agent processes, Kestrel connections, or steer queues.
- **Contention minimization**: `SessionWriter.Entries()` serves cached in-memory history; `boardSerial` decouples board disk writes from `Session.gate`; `gitDirtyFiles` uses single-flight caching; `Catalog.load` caches with a 2-second TTL; SSE coalesces burst `Delta` events per subscriber without dropping lifecycle or committed entries.
- **Verified locally**: stress-tested at 1,024 concurrent sub-agents in `tests/Galatea.Tests/AgentsTests.fs` on Linux x64.

## 9. Responsibilities and Dependencies

Project dependency DAG (strictly one-way):

```text
tests/Galatea.Tests ──▶ src/Galatea ──▶ src/Galatea.Server ──▶ src/Galatea.Engine ──▶ src/Galatea.Core
```

| Project | Role | Key modules |
|---|---|---|
| `src/Galatea.Core` | Pure loop & history semantics (zero I/O, zero external packages) | `Domain`, `History`, `Context`, `Loop` |
| `src/Galatea.Engine` | Session runtime, persistence, tools, providers, multi-agent, safety review | `Config`, `Journal`, `Workspace`, `Process` + `native/galatea_spawn.c`, `Providers/*`, `SafetyReview`, `Agents`, `Memory`, `Catalog`, `Hooks`, `Mcp`, `Web`, `Tools`, `Engine` |
| `src/Galatea.Server` | Thin Kestrel HTTP+SSE host, scheduler, and `EngineClient` HTTP implementation | `Scheduler`, `Api`, `Host`, `Client` |
| `src/Galatea` | Executable composition root, CLI, terminal engine, TUI, and Avatar | `Cli`, `LocalServer`, `Maintenance`, `Terminal/*`, `Avatar/*`, `Tui/*`, `Program` |
| `src/Shared` | Shared `internal` compile-included host utilities | `Sync`, `UnixFileStatus`, `HostPaths`, `HostFilePath`, `JsonPrimitives`, `ImageInput` |
| `tools/Build` | Self-contained F# build, lint, test, install, and NativeAOT runner | `ProcessRunner`, `TestSuites`, `LocalInstall`, `AvatarGlyphs`, `AvatarNative`, `Aot`, `AotSmoke`, `Program` |

## 10. Terminal, TUI, and Avatar

- `src/Galatea/Terminal/` owns raw terminal device I/O, escape/keyboard decoding, Unicode cell width, `CellBuffer`, layout, and `--no-alt-screen` inline mode with zero dependency on engine or server types.
- `src/Galatea/Tui/` binds strictly to `EngineClient`, providing transcript rendering, composer (`@file` and `/` completion, `$EDITOR`, OSC 52 clipboard/image paste), slash commands, VS Code themes, and approval prompts.
- `src/Galatea/Avatar/` provides optional 2D Companion art packs and a 3D PMX/VMD renderer backed by `wgpu-native` (`src/Galatea/Avatar/Native/wgpu-renderer.c`), rendering via terminal cells, Sixel, or Kitty graphics protocols.

## 11. Qualification Limits

- Automated CI verifies Linux x64 (lint, unit, integration/e2e, terminal lifecycle, avatar glyph reproducibility, native avatar ABI, NativeAOT publish + smoke) and macOS (unit, avatar ABI, terminal device).
- Live provider API calls (OpenAI, ChatGPT OAuth, Anthropic, Gemini) and interactive GPU hardware rendering are not executed in offline CI and require real credentials or a Vulkan/Metal-capable display/driver.
