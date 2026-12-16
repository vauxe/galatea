# Galatea Architecture

Authoritative design and implementation reference for Galatea — a single-user F#/.NET 11 NativeAOT coding agent harness for Linux, WSL2, and macOS.

## Contents

- [1. Design Principles](#1-design-principles)
- [2. Project Layout and Dependencies](#2-project-layout-and-dependencies)
- [3. Execution Topology and Server API](#3-execution-topology-and-server-api)
- [4. Storage and Crash Recovery](#4-storage-and-crash-recovery)
- [5. Core Execution Model](#5-core-execution-model)
- [6. Runtime Subsystems](#6-runtime-subsystems)
- [7. Multi-Agent Tree and Blackboard](#7-multi-agent-tree-and-blackboard)
- [8. Safety Review and Autonomy](#8-safety-review-and-autonomy)
- [9. Terminal, TUI, and Avatar](#9-terminal-tui-and-avatar)

## 1. Design Principles

1. **Single-user local tool**: no multi-tenant isolation, database servers, or distributed consensus.
2. **Pure iterative agent loop**: `Galatea.Core` separates pure history, context projection, and loop control from all I/O, providers, tools, transport, and UI.
3. **High default autonomy with explicit host boundaries**: agents run with normal OS user permissions (no built-in OS sandbox; isolate untrusted repositories externally in a container) guarded by static hard-blocks, read-only LLM `SafetyReview`, post-hook anti-TOCTOU checks, and non-secret child environment allowlists.

## 2. Project Layout and Dependencies

Project dependency DAG (strictly one-way; higher layers may also reference lower layers directly):

```text
tests/Galatea.Tests ──▶ src/Galatea ──▶ src/Galatea.Server ──▶ src/Galatea.Engine ──▶ src/Galatea.Core
```

| Project | Role | Entry points |
|---|---|---|
| `src/Galatea.Core` | Pure event, history, context, and loop semantics (zero I/O, zero NuGet deps outside `FSharp.Core`) | `Domain.fsi`, `History.fsi`, `Context.fsi`, `Loop.fsi` |
| `src/Galatea.Engine` | Session runtime, persistence, tools, native spawn shim, providers, multi-agent trees, safety review | `Engine.fsi`, `Journal.fsi`, `Tools.fs`, `SafetyReview.fsi`, `Providers/`, `native/galatea_spawn.c` |
| `src/Galatea.Server` | Thin Kestrel HTTP+SSE host, scheduler, and HTTP `EngineClient` implementation | `Host.fsi`, `Scheduler.fsi`, `Api.fs`, `Client.fs` |
| `src/Galatea` | Executable composition root, CLI, terminal engine, TUI, and 2D/3D Avatar | `Program.fs`, `Cli.fs`, `Terminal/`, `Tui/`, `Avatar/` |
| `src/Shared` | Per-assembly `internal` host utilities (locks, Unix file status, path canonicalization, JSON/image helpers) | Included via `<Compile Include>` |
| `tools/Build` | Standalone F# build, format, test, local-install, native avatar, and NativeAOT runner | `tools/Build/Program.fs` (`--list`) |

## 3. Execution Topology and Server API

```text
Clients (all consume the EngineClient record)
├── Interactive TUI + optional 2D Companion / 3D Avatar backdrop (local server, --remote, or --no-daemon)
├── Headless CLI (`galatea -p`: routes through a running server on --session resume, else direct Engine)
└── Background & automation CLI (`--bg`, `attach`, `agents`, `logs`, `stop`, `schedules`, HTTP+SSE clients)
                         │
                         │ HTTP/1.1 + JSON + SSE (Kestrel SlimBuilder, reflection-free handlers)
                         ▼
galatea server (`Galatea.Server`, exclusive server.lock)
├── Atomic 0600 Unix socket (`server.sock` via ListenHandle; private runtime/tmp fallback for long paths)
├── Optional Bearer-only loopback TCP (`--listen 127.0.0.1:<port>` or `[::1]:<port>`)
├── Scheduler (single-flight user-owned `schedules.json` cron & one-shot timers)
└── Galatea.Engine (sessions, providers, tools, processes, sub-agent trees, blackboard, SafetyReview)
    └── Galatea.Core (pure Event/History/Context/Loop semantics)
```

### HTTP+SSE API (`src/Galatea.Server/Host.fs`, `Api.fs`, `src/Galatea.Engine/Engine.fsi`)

| Endpoints | Contract |
|---|---|
| `GET /v1/health`, `GET /v1/models`, `POST /v1/shutdown?ifIdle=true` | Protocol version, binary hash, active session/drain state, configured models, and graceful shutdown (`ifIdle=true` atomically drains under lock or returns `409 Conflict` when busy) |
| `GET/POST /v1/sessions`, `DELETE /v1/sessions/{id}` | List or create root sessions (stripping client `env` over TCP), or stop and cascade-delete root + children + `shared/` + clean worktrees |
| `GET /v1/sessions/{id}/history?afterSeq=N`, `GET /v1/sessions/{id}/board?afterSeq=N`, `GET /v1/sessions/{id}/runs/{runId}` | Live snapshot and `activePath` entries after `N`, blackboard posts after `N`, and run state (`Running`, `Completed`, or `Unknown`) |
| `POST /v1/sessions/{id}/command` | Dispatches `SessionCommand` (`Engine.fsi`); `Steer` and `Cancel` also accept an active child session ID directly |
| `POST /v1/sessions/{id}/media`, `GET /v1/sessions/{id}/media/{fileId}` | Validated image upload/download with a bounded unsettled image window across `Event.Input` and `Event.ToolResult` |
| `GET /v1/sessions/{id}/events?afterSeq=N` | Snapshot-then-SSE fan-out with per-subscriber `Delta` coalescing and lossless lifecycle/committed events |
| `GET/POST/DELETE /v1/schedules`, `POST /v1/schedules/{id}/run` | Manage and manually trigger user-owned schedules |

Key server invariants:
- **Socket security**: binds a temporary socket in a `0700` directory, sets `0600`, starts listening, atomically renames to `server.sock`, and passes the descriptor to Kestrel via `ListenHandle`. If `GALATEA_HOME/server.sock` exceeds Unix `SUN_PATH` safety limits, it falls back to a private per-user directory under `$XDG_RUNTIME_DIR` or `/tmp`. Clients verify UID and `0600` mode before connecting.
- **Bearer-only loopback TCP**: `--listen` persists a `0600` random Bearer token (`server.token` or `--token-file`), checks `Authorization: Bearer` in constant time (`FixedTimeEquals`), enforces exact `Host` matching, never issues cookies, and rejects non-loopback binds. Non-loopback `--remote` URLs require HTTPS.
- **Single-flight scheduler**: loads strictly user-owned `schedules.json`, enforces single-flight per schedule ID, skips missed ticks after restart or sleep, atomically disarms one-shot entries before launch, defaults writable Git runs to `worktree = true`, and expires unattended approvals.

## 4. Storage and Crash Recovery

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
├── chatgpt/                     # 0700 dir with 0600 ChatGPT OAuth registrations, refresh locks, and pre-send journals
├── sessions/<session-id>/       # Identical layout for root and child sessions
│   ├── meta.json                # Atomic-replace session metadata
│   ├── history.jsonl            # Append-only event log (sole authoritative history)
│   ├── board.jsonl              # Root-only persistent session blackboard (0600, O_NOFOLLOW)
│   ├── lock                     # Non-blocking CLOEXEC flock (never unlinked while session exists)
│   └── files/                   # Immutable spillovers/images, process logs, and append-only review.log
├── memory/                      # user.md + projects/<slug-hash>.md
├── agents/<name>.md             # User role templates (reflection-free frontmatter + prompt)
├── skills/<name>/SKILL.md       # User skill bundles
├── themes/<id>.json             # Optional VS Code color themes
├── companions/<id>/             # Optional 2D companion packs
├── shared/<root-id>/            # Root-run handoff scratchpad ($GALATEA_SHARED)
└── worktrees/<id>/              # Git worktree checkouts (`galatea/<name>-<short-id>`)
```

Recovery invariants (`src/Galatea.Engine/Journal.fs`):
1. **Atomic replace**: metadata, config, preferences, schedules, memory, OAuth state, and workspace `edit` write a same-directory temporary file and rename atomically (`0600` via `UnixCreateMode` for private files).
2. **Single-writer JSONL**: `history.jsonl` and `board.jsonl` open with `O_NOFOLLOW` under an exclusive `flock`. Only the lock-holding writer truncates an unterminated trailing line on open; corruption in any terminated line fails loudly.
3. **Object before pointer**: `files/<id>` is published atomically before the referencing JSONL entry is appended.
4. **Idempotent pairing repair**: `Event.ModelTurn(ToolCalls)` persists before tool execution. On open, cancel, or `kill`, `History.repair` appends synthetic error `ToolResult` entries for unpaired calls instead of replaying side effects.
5. **Immutable history (`Rewind` and `Fork`)**: `Rewind(toSeq)` validates a settled boundary on `activePath` (or `0` to reset), appends `Event.Rewind`, and rebuilds the active board projection from history. `Fork` copies `activePath` up to a settled cutpoint, remaps `Compaction.uptoSeq`, copies pre-cutpoint `files/`, and reconciles active board posts. `latestNote` is projected purely from succeeded `note` calls on `activePath` after the latest compaction.

## 5. Core Execution Model

`Galatea.Core` defines the pure event model, projections, and iterative loop driver:
- **5 `Event` cases**: `Input`, `ModelTurn`, `ToolResult`, `Compaction`, `Rewind`.
- **Pure projections**: `History.activePath` folds `Rewind` entries in O(N); `History.repair` detects unpaired tail calls and validates settled cutpoints; `Context.project` builds `{ systemPrefix; summary; messages }` with scoped `Opaque(ReplayScope, payload)` replay.
- **Iterative driver (`Loop.run`)**: repairs tail history, enforces step and budget limits, drains queued inputs, runs prefix-reusing proactive compaction (`tool_choice: "none"`) above `compactAtTokens` with reactive `ContextLimit` fallback, executes contiguous `Parallel`/`Serial` tool slices (cancelling and awaiting siblings on `NeedsUser` or cancellation and persisting synthetic results for unstarted calls), breaks identical consecutive failure loops, and checks `drainInputs` once more before returning `Outcome.Finished`.

## 6. Runtime Subsystems

### Standing Tools (`src/Galatea.Engine/Tools.fs`)

| Tool | Dispatch | Scope and contract |
|---|---|---|
| `read` | `Parallel` | `list`, `text`, `search` (`NonBacktracking`), `output` (spillover), and `image` via component-wise `O_NOFOLLOW` traversal |
| `edit` | `Serial` | `create`, `replace` (single or atomic non-overlapping batch), and `delete` via `O_NOFOLLOW` parent `dirfd`, per-canonical-path lock, BOM/CRLF/mode preservation, and unified diff |
| `shell` | `Serial` | Per-agent `ProcessTable` (`exec`, `send`, `wait`, `kill`) supporting pipe and interactive PTY sessions |
| `board` | `Serial` | `read(after_seq)`, `peers`, and `post(text, mentions)` on the root session's `board.jsonl` |
| `agent` | `Serial` | Per-parent `.NET Task` tree (`spawn`, `send`, `wait(Any \| All)`, `kill`) with bounded nesting depth |
| `note` | `Serial` | Bounded single-argument working note projected from `history.jsonl` |
| `memory` | `Serial` | Root-only `read` / `update` on `user.md` and `projects/<slug-hash>.md` with SHA-256 conflict check |
| `ask_user` | `Serial` | Root-only interactive prompt (`NeedsUser` / exit `2` in `-p`) |
| `web_fetch` | `Parallel` | HTTP/HTTPS fetch without proxies or cookies, manual redirect validation (no HTTPS downgrade), and global-unicast IP filtering on connect |
| `tool_search` / `mcp__*` | `Serial` | Lazy-started user-configured stdio and Streamable-HTTP MCP servers (`ModelContextProtocol.Core`, root-shared concurrent `McpManager`, frozen per-session schemas) |

### Process Execution (`src/Galatea.Engine/Process.fs`, `native/galatea_spawn.c`)

- An async-signal-safe C11 spawn shim resets signal dispositions and masks, creates a new session (`setsid`, plus `TIOCSCTTY` for PTYs), sets Linux `PR_SET_PDEATHSIG` with a parent-PID check, closes inherited FDs without post-`fork` allocation, and reports `execve` errno over a `CLOEXEC` pipe.
- Dedicated persistent spawner threads keep `PR_SET_PDEATHSIG` stable across `.NET` thread-pool churn.
- A sharded POSIX `poll()` reactor (Linux `pidfd_open`, macOS `SIGCHLD` wakeup) reaps child exits asynchronously; startup raises the soft `RLIMIT_NOFILE` ceiling.

### Providers, Catalog, and Hooks

- **Providers (`src/Galatea.Engine/Providers/`)**: OpenAI Responses, ChatGPT subscription OAuth (`ChatGptAuth.fs`: SIWC + PKCE + JWKS + `0600` pre-send refresh journal under `flock`), OpenAI-Compat (Chat Completions), Anthropic Messages, and Gemini. Uses shared HTTP/2 transport without auto-redirects or cookies, configurable inference concurrency (`maxConcurrentInfer`), `--fallback-model`, transient `429`/`5xx` backoff releasing the concurrency gate during sleep, and outer `--json-schema` validation with up to one tool-free correction turn.
- **Catalog (`Catalog.fs`)**: reflection-free frontmatter loader for `agents/<name>.md` and `skills/<name>/SKILL.md` with short-TTL caching. Repo `.galatea/` entries never shadow user names, cannot choose a `model`, and can only tighten restrictions.
- **Hooks (`Hooks.fs`)**: user-only `pre_tool_use` and `post_tool_use` commands run with the server's non-secret environment allowlist and bounded timeout/output. Any non-zero exit, timeout, or spawn failure fails closed on `pre_tool_use`.

## 7. Multi-Agent Tree and Blackboard

- **Task tree (`src/Galatea.Engine/Agents.fs`)**: parents track active child runs and a persistent child index hydrated from child `meta.json` files. Idle children hold zero `flock` and zero open FDs: child `history.jsonl` opens and closes on demand per write, and the child `SessionWriter` (holding its `flock`) closes asynchronously on teardown. `spawn` enforces monotonic privilege attenuation (`readonly` and `autonomy`) and supports `context = Fresh | Fork` and native Git `worktree = true` (zero-diff worktrees auto-clean on teardown/delete; dirty or committed worktrees are preserved).
- **Session blackboard (`sessions/<rootId>/board.jsonl`)**: provides lateral peer-to-peer coordination without replacing parent-child ownership. Agents and users post messages with explicit `@name` or `@all` mentions (`board` tool, command API, or TUI `/board`). Board persistence runs on a dedicated asynchronous write lane decoupled from history writes, retains a bounded rolling in-memory post window, and delivers mention notices directly into running targets' steer channels.

## 8. Safety Review and Autonomy

Across all autonomy levels (`Auto` default, `Ask`, and `Full`), Galatea always enforces engine-owned journal/audit protection (`board.jsonl`, `review.log`), sub-agent root-only tool restrictions, read-only session mode (`--readonly` / `/plan`), and `--add-dir --ro` for `edit` targets and `shell.exec` working directories (including symlink aliases; shell command bodies are not statically parsed for writes).

Tool authorization and hook execution (`src/Galatea.Engine/Tools.fs`, `SafetyReview.fs`) run in four steps:

1. **Static hard-block & fast path (`Auto` / `Ask`)**: before any fast path, canonical path checks against runtime `HOME`, `XDG_CONFIG_HOME`, `GALATEA_HOME`, and `~/.galatea` escalate host credentials, `.git/hooks`, `.git/config`, shell startup/persistence files, system roots, and destructive root/home wipes. Only the active `GALATEA_HOME` permits exceptions for `shared/`, `worktrees/`, and scoped reads of skills and session files. Safe in-scope actions (`read`, `safeCommands`, `webFetchAllowlist`, in-workspace `agent.spawn`, and under `Auto` in-workspace `edit`) pass immediately; under `Ask`, all other actions prompt directly. Host-side `git` helpers always disable pager, hooks, `fsmonitor`, and custom SSH commands via explicit `-c` overrides.
2. **Read-only LLM `SafetyReview` (`Auto` non-fast-path)**: runs a bounded ephemeral `Loop.run` on `config.reviewModel` (or the session's active model) under its own `reviewConcurrency` gate, with bounded read-only file inspection (hard-denying Stage 1 paths and secret filenames such as `.env`/`*.pem`/`*.key`), grounded strictly in root `InputSource.User` intent (never tainted by `InputSource.Notice`), modified files, single-flight cached `git status` dirty files, and recent `shell.send` I/O context.
3. **Fail-closed verdict, audit & approval**: every verdict is appended to `sessions/<id>/files/review.log` (failing closed to `AskUser` if audit logging fails on an `Allow`). `Allow` continues, `Deny` refuses immediately, and `AskUser` (including timeout, parse, or provider errors) suspends on an `ApprovalId` interactively or settles as `NeedsUser` / child refusal in `-p`.
4. **`pre_tool_use` hooks & anti-TOCTOU verification**: after authorization succeeds, `pre_tool_use` hooks run (fail-closed). If Step 2 inspected any files, each one is re-resolved via `O_NOFOLLOW` to verify its canonical path and SHA-256; any mismatch or access failure escalates to user approval before the tool executes.

## 9. Terminal, TUI, and Avatar

- `src/Galatea/Terminal/` owns raw terminal device I/O, escape/keyboard decoding, Unicode cell width, `CellBuffer`, layout, and `--no-alt-screen` inline mode with zero dependency on engine or server types.
- `src/Galatea/Tui/` consumes `EngineClient` for session runtime/transport and the `Galatea.Server` schedule callback for `/schedules` (unavailable with `--no-daemon`), alongside local-only helpers for `@path` completion, `/memory`, `/diff`, `!cmd`, `/setup`, and `/config`. It provides transcript rendering, composer (`@path` and `/` completion, `$VISUAL`/`$EDITOR` handoff, OSC 52 clipboard copy fallback, and native OS clipboard text/image paste), slash commands, VS Code themes, and approval prompts.
- `src/Galatea/Avatar/` provides optional 2D Companion art packs and a unified 3D renderer supporting PMX (+ VMD) and VRM 0.x/1.0 (`.vrm`) models with MToon shading and SpringBone physics, backed by `wgpu-native` (`src/Galatea/Avatar/Native/`) and outputting via terminal cells, Sixel, or Kitty graphics protocols.
