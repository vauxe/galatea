# Galatea Target Architecture

> Clean-slate, minimal-complexity target design for a single-user F#/.NET 11 NativeAOT agent harness on Linux/WSL2 and macOS. Assumes **zero backward compatibility** with legacy code, SQLite schemas, or NDJSON v9 wire protocols. For the current implemented codebase, see [ARCHITECTURE.md](../ARCHITECTURE.md).

## 1. First Principles and Product Posture

Every mechanism in Galatea derives from **two axioms** plus one operational goal:

1. **Single user**: a local personal tool—no multi-tenant isolation or distributed consensus.
2. **Agent loop**: an iterative loop pairing language-model inference with bounded, capability-scoped tool execution.
3. **Maximal default autonomy with minimal complexity**: give both root and sub-agents full host development capabilities by default, protect against destructive mistakes and exfiltration via a **strengthened read-only LLM safety reviewer** (`Auto`) + hard static blocks + clean credential isolation, and delegate adversarial hostile-repository isolation to real OS containers (Docker/Podman/devcontainer) rather than maintaining fragile bespoke kernel sandboxes.

**Subtraction-first choices** (each eliminates a whole failure class):
- **Real containers over bespoke `bwrap`/Seatbelt sandboxes**: Deletes ~1,000+ LOC of dual-OS mount/rule-order gymnastics, `.git/config` filter parsers, and `git clone` workarounds—plain `git worktree` and interactive PTYs work natively out of the box.
- **Pure `.NET Task` multi-agent over a 6-state Swarm engine**: `spawn` / `send` / `wait(Any | All)` / `kill` over private `Task`s deletes `board.jsonl` dual cursors, `Working|Closing|Sleeping|Waiting|Killing|Killed` transitions, `waitWakeup` mutual deadlocks, and `auto-handoff` heuristics.
- **Single-owner thin HTTP+SSE Server without caching layers**: When a server is running, session writes go through `server.sock` (no cross-process `flock` races, no `beforeSeq` offset cache, no `stateVersion` protocol, no localhost cookies).
- **Zero SQLite, zero 2PC, zero shadow files**: Per-session append-only `history.jsonl` + small `meta.json` + immutable `files/` + user `schedules.json`.

| Dimension | Target Decision |
|---|---|
| Platforms | Linux / WSL2 and macOS (single NativeAOT binary; run inside Docker/Podman for untrusted third-party repos) |
| Execution topology | Thin Kestrel SlimBuilder HTTP/1.1 + JSON + SSE server (`Galatea.Server`, atomic `0600` `server.sock`, optional Bearer-only `127.0.0.1` listener) + direct in-process `-p` / `--no-daemon` |
| Persistence & recovery | Single `~/.galatea/` root; per-session append-only `history.jsonl` + atomic `meta.json` + immutable `files/` + `schedules.json`; writer-only torn-tail truncation + idempotent `[Interrupted]` repair |
| Core (`Galatea.Core`) | Pure helpers (`History`, `Context`, `Loop`) + ~90-LOC `Loop.run`; **5 irreducible `Event` cases** (`Input`, `ModelTurn`, `ToolResult`, `Compaction`, `Rewind`); zero I/O, zero `waitWakeup` |
| Standing tools | 6 orthogonal tools: `read`, `edit` (single/batch atomic replace + diff), `shell` (pipe/PTY + external CLIs), `agent` (`spawn`/`send`/`wait`/`kill`), `note`, `memory` (root-only) |
| Safety & autonomy | 3 modes: **`Auto`** (default: maximal capability + canonical static hard-block + **strengthened multi-read LLM `SafetyReview` with post-hook SHA-256 anti-TOCTOU**), **`Full`** (zero review latency for containers/overnight), **`Ask`** (user confirms shell/out-of-workspace/mutating ops) |
| Providers | OpenAI Responses, ChatGPT subscription OAuth (SIWC + PKCE + JWKS + refresh journal), OpenAI-Compat (Ollama/vLLM/LM Studio/DeepSeek/Qwen/Kimi/xAI/GLM), Anthropic Messages, Gemini; native `web_search`, `--fallback-model`, scoped `Opaque` replay |
| Vertical extensions | `ChatGptAuth.fs`, `Catalog.fs` (Skills + `agents/<name>.md`), `Hooks.fs` (`pre_tool_use`/`post_tool_use`), `Mcp.fs` (lazy-start, frozen schemas), `Web.fs` (IP-pinned SSRF-safe `web_fetch`), `Scheduler.fs` (single-flight cron/timers in `Galatea.Server`) |
| Project layout | 4 production `.fsproj` projects (`Galatea.Core` ← `Galatea.Engine` ← `Galatea.Server` ← `Galatea`) + `Galatea.Tests`; reuses existing `Terminal/`, `Avatar/`, and TUI visual assets |
| Size hypothesis | Core (~450–650 LOC) + Engine (~2,200–3,200 LOC) + Server (~300–450 LOC): **~2,950–4,300 production LOC**, unmeasured until built |

---

## 2. Execution Topology and Thin HTTP+SSE Server

```text
Clients (all consume the same compact EngineClient record)
├── Terminal TUI + Avatar backdrop (connects to local server, --remote <url>, or --no-daemon in-process)
├── Headless CLI (`galatea -p` calls server if running on same session, else runs Engine directly; `--bg`/`attach`/`agents`/`logs`/`stop`/`schedules` call server)
└── Authenticated HTTP+SSE API clients (future Web UI / automations on 127.0.0.1 or SSH/Tailscale)
                         │
                         │ HTTP/1.1 + JSON + SSE (Kestrel SlimBuilder + reflection-free RequestDelegate)
                         ▼
galatea server (single NativeAOT binary; exclusive server.lock)
├── Galatea.Server (~300–450 LOC — zero UI/Avatar deps)
│     ├── Atomic 0600 Unix socket (`server.sock` via ListenHandle) + optional Bearer-only `127.0.0.1:<port>`
│     ├── Scheduler.fs (~100 LOC — single-flight user-owned schedules.json cron & one-shot timers)
│     └── Stateless `afterSeq` history reads (direct JSONL scan, ~2–5 ms) & lock-minimal snapshot-then-SSE fan-out
├── Galatea.Engine (~2,200–3,200 LOC — session/team runtime, zero HTTP-server/Scheduler/UI/Avatar deps)
│     ├── Providers (global inference SemaphoreSlim + dedicated SafetyReview SemaphoreSlim) / Journal / Workspace / Process / SafetyReview / Memory / Catalog / Hooks / Mcp / Web
│     └── Bound tools: read / edit / note / memory / shell (per-agent ProcessTable) / agent (per-parent Task children)
├── Galatea.Core (~450–650 LOC — pure semantics + ~90-LOC Loop.run, zero I/O)
└── Local Storage (~/.galatea/, single root overridable via GALATEA_HOME)
```

### EngineClient Contract & Minimal API Surface (~9 Endpoints)

`Tui/` depends solely on a compact `EngineClient` record implemented by `Galatea.Server.Client` (HTTP+SSE over `unix://server.sock` or `--remote`) and `InProcessEngineClient` (`--no-daemon`):

```fsharp
[<NoEquality; NoComparison>]
type EngineClient = {
    listModels: CancellationToken -> Task<ModelInfo list>
    listSessions: CancellationToken -> Task<SessionSummary list>
    createSession: SessionCreate -> CancellationToken -> Task<SessionSummary>
    deleteSession: SessionId -> CancellationToken -> Task<unit>
    getHistory: SessionId -> afterSeq: int64 -> CancellationToken -> Task<HistorySnapshot>
    sendCommand: SessionId -> SessionCommand -> CancellationToken -> Task<CommandReply>
    uploadMedia: SessionId -> MediaUpload -> CancellationToken -> Task<MediaRef>
    getMedia: SessionId -> fileId: string -> CancellationToken -> Task<Stream>
    subscribe: SessionId -> afterSeq: int64 -> CancellationToken -> IAsyncEnumerable<ServerEvent>
    manageSchedules: ScheduleOp -> CancellationToken -> Task<ScheduleReply>
}
```

(`SessionCommand` covers `UserInput` [with optional media], `Steer`, `Approve(approvalId, decision)`, `Cancel`, `Compact(focus)`, `Rewind(toSeq)`, `Fork(cutSeq)`, `Rename(title)`, `UpdateSettings(plan|model|autonomy|addDir)`, `KillProc(procId)`, and `Btw(question)`.)

| Endpoint | Purpose |
|---|---|
| `GET /v1/health`, `GET /v1/models`, `POST /v1/shutdown?ifIdle=true` | Protocol version + `binaryHash`, active session count, configured models, and atomic idle-only shutdown under the session-registry lock |
| `GET /v1/sessions`, `POST /v1/sessions`, `DELETE /v1/sessions/{id}` | List root sessions (`Working`/`NeedsApproval`/`Idle`), start a session (capturing local caller's `cwd` + allowlisted non-secret env; `--remote` passes explicit server-side `cwd` without client `PATH`), or stop and cascade-delete root + children + `shared/` + `worktrees/` under the server registry lock |
| `GET /v1/sessions/{id}/history?afterSeq=N` | Returns live snapshot (status, `pendingApprovals: Map<ApprovalId, ApprovalRequest>`, active children & procs), authoritative `activePath` entries after `N`, and engine-derived `latestNote` |
| `POST /v1/sessions/{id}/command` | Dispatches `SessionCommand` (`user`, `steer`, `approve`, `cancel`, `compact`, `rewind`, `fork`, `rename`, `update_settings`, `kill_proc`, `btw`) |
| `POST /v1/sessions/{id}/media`, `GET /v1/sessions/{id}/media/{fileId}` | Validated image upload/download for `--remote` / HTTP clients (`/paste`, `-i`) |
| `GET /v1/sessions/{id}/events?afterSeq=N` | Under the per-session lock, registers a bounded per-subscriber queue and captures `(snapshotSeq, liveStatus, pendingApprovals, activeChildren, activeProcs)`; outside the lock, reads `(afterSeq..snapshotSeq]` and streams SSE (deduping queued events `<= snapshotSeq`), disconnecting slow subscribers to reconnect via `?afterSeq` |
| `GET/POST/DELETE /v1/schedules`, `POST /v1/schedules/{id}/run` | Manage and trigger user-owned cron & one-shot timers stored in `schedules.json` |

Key server invariants:
- **Single-owner simplicity**: When a local server is alive, `galatea -p --session <id>` routes through `server.sock` instead of racing the server for `flock`; `--no-daemon` starts standalone sessions guarded by per-session `flock`.
- **Safe launch env allowlist**: Local `POST /v1/sessions`, child `shell`s, `Hooks.fs`, and stdio `Mcp.fs` forward an explicit allowlist of non-secret development variables (`PATH`, locale, virtualenvs, toolchain paths) while stripping provider/cloud/server Bearer/MCP secrets and hijack variables (`LD_PRELOAD`, `DYLD_INSERT_LIBRARIES`, `BASH_ENV`, `GIT_SSH_COMMAND`). `Hooks.fs` and host `git` helpers always run on the **server's own clean `PATH`**, never a session's client/workspace `PATH`; `--remote` sessions omit client-local `PATH`/env entirely.
- **Race-free `0600` socket & atomic idle upgrades**: Bind a short temp Unix socket inside `0700` `~/.galatea/` (or relative to its `0700` dirfd to stay under macOS's 104-byte `SUN_PATH` limit when `GALATEA_HOME` is deep), `chmod 0600`, `listen()`, atomically `rename()` to `server.sock`, and hand the FD to Kestrel via `ListenHandle`; clients verify UID and `0600` before connecting. Local `binaryHash` auto-restart calls atomic **`POST /v1/shutdown?ifIdle=true`** (checked under the server's session-registry lock, blocking new admissions once draining and returning `409 Conflict` if any session is active—eliminating TOCTOU races with `--bg` or `Scheduler.fs`). Non-loopback `--remote` URLs require HTTPS.
- **Bearer-only localhost TCP**: Default bind is **only** `0600` `server.sock`. `--listen 127.0.0.1:<port>` generates a 256-bit random token persisted atomically with `UnixCreateMode = 0600` (`~/.galatea/server.token`, overridable via `--token-file` / `GALATEA_SERVER_TOKEN`), requires `Authorization: Bearer` (verified with `CryptographicOperations.FixedTimeEquals`) on **every** endpoint (no plain-HTTP `127.0.0.1` cookies, eliminating cross-port cookie theft; browser clients consume SSE via `fetch()` + `ReadableStream`), rejects requests whose `Host` header does not match the exact bound literal (`127.0.0.1:<port>` / `[::1]:<port>`), and never binds unauthenticated `0.0.0.0`.
- **Single-flight `Scheduler.fs` (~100 LOC)**: Lives in `Galatea.Server`, loads strictly user-owned `schedules.json`. Enforces single-flight per schedule ID, skips missed ticks on server restart or laptop sleep/resume, **atomically disarms one-shot entries in `schedules.json` before launching** (preventing double-fire on restart/clock skew), defaults any non-`readonly` scheduled run on a Git repo with a valid `HEAD` to `worktree = true` (reaped via `DELETE /v1/sessions/{id}` or `galatea clean`), and bounds unattended `NeedsApproval` TTL to `min(defaultTtl, interval / 2)` (default 15 min for one-shot timers, expiring as `Deny`).

---

## 3. Storage, Atomicity, Recovery, and CLI Contract

### 3.1 Storage Layout (Single `~/.galatea/` Root)

```text
~/.galatea/                     # Single global root (0700; overridable via GALATEA_HOME)
├── config.json                 # Providers, models, reviewModel, Autonomy, MCP, Hooks, optional safeCommands & webFetchAllowlist
├── tui.json                    # Terminal UI preferences: theme, Avatar/Companion settings
├── schedules.json              # User-owned cron & one-shot timers
├── AGENTS.md                   # Optional cross-project user instructions
├── server.lock / server.sock   # Exclusive server lock + 0600 Unix socket
├── server.token                # Optional 0600 Bearer token (created when --listen 127.0.0.1:<port> is used)
├── keys/                       # Optional 0600 API key files
├── chatgpt/                    # 0600 ChatGPT SIWC OAuth registrations, refresh locks & pre-send journals
├── sessions/<session-id>/      # Identical layout for root and child sessions
│   ├── meta.json               # Small atomic-replace metadata (role: Root|Child, parentId, childName, title, cwd, addDirs, model, autonomy, worktree)
│   ├── history.jsonl           # Sole authoritative append-only event log (single writer)
│   ├── lock                    # OS non-blocking flock (CLOEXEC, never inherited; never unlinked while session exists)
│   └── files/                  # Immutable tool spillover outputs, images, process logs, review.log
├── memory/
│   ├── user.md                 # Cross-project user preferences & habits (<= 8 KB)
│   └── projects/<project-id>.md# Keyed by canonical git-common-dir (fallback: workspace path)
├── agents/<name>.md            # User role templates (YAML frontmatter + Markdown prompt)
├── skills/<skill-name>/SKILL.md# User Skill bundles
├── themes/<id>.json            # Optional custom VS Code color themes
├── companions/<id>/            # Optional 2D Companion art packs
├── shared/<root-id>/           # Root-run handoff scratchpad ($GALATEA_SHARED)
└── worktrees/<id>/             # Plain `git worktree add` checkouts (branch galatea/<name>-<short-id>)
```

No SQLite database, no session registry table (enumerate `sessions/*/meta.json`, filtering `role = Root` for `/resume`), no persisted `running` flag, no `board.jsonl`, and **no shadow `note.md` file** (`Journal.latestNote` projects it from succeeded `note` calls on `History.activePath`).

### 3.2 Atomicity and Crash Recovery Invariants

1. **Single-file atomic replace** (`meta.json`, `config.json`, `schedules.json`, `memory/*.md`, `chatgpt/*.json`, workspace `edit`): same-directory temp file → flush → POSIX `rename()` (`memory/*.md` checks content hash and returns latest content+hash on conflict; `edit` holds a per-canonical-path lock and checks exact baseline).
2. **Single-writer append-only `history.jsonl`**: guarded by `flock`; only validated single-line JSON + `\n` records are appended. Default `Flush` to OS page cache survives `SIGKILL` at microsecond latency (optional strict `fsync`). Only the `flock`-holding writer truncates an unterminated or NUL-padded trailing line on open; corruption in any terminated line fails loudly.
3. **Immutable object before pointer**: `files/<id>` atomically renames *before* appending the referencing JSONL event.
4. **Universal idempotent pairing repair**: Persist `Event.ModelTurn(ToolCalls)` *before* executing tools. On session open (strictly *before* appending any new `Event.Input`) and immediately on `Ctrl-C` / `agent.kill`, `History.repair` appends synthetic `Event.ToolResult` (`"[Interrupted: execution did not complete; inspect workspace/git before retrying]"`, `isError = true`) for any unpaired `ToolCall`—**never auto-replaying**. Prior-process `proc_id` handles are dead on restart.
5. **Immutable history with in-session `Rewind` & clean `Fork`**: `history.jsonl` is never truncated in place. `Rewind` validates a settled turn boundary `toSeq` on `activePath` and appends `Event.Rewind(toSeq)`. `Fork` copies `activePath` up to a settled cutpoint into a new session—**remapping `Compaction.uptoSeq` when renumbering `seq`**—and hardlinks/copies pre-cutpoint `files/`. Neither claims to undo filesystem or `shell` side effects.

### 3.3 CLI Contract

```sh
galatea -p [--session <id>] [--agent <name>] [--cwd <dir>] [--add-dir [--ro] <dir>] [-i|--image <path>] \
  [--model <name>] [--fallback-model <name,...>] [--readonly] [--autonomy auto|full|ask] \
  [--max-tokens <n>] [--max-time <dur>] [--output-format text|json|stream-json] \
  [--json-schema <schema-or-file>] "<prompt>"

galatea [--agent <name>] [--no-daemon] [--remote <url>] [--no-alt-screen]
galatea --bg "<prompt>" | attach <id> | agents | logs <id> | stop <id>
galatea server start|status|stop|restart [--listen 127.0.0.1:<port>]
galatea schedules list|add|remove|run <id>
galatea setup | auth login|status|logout [auth-file] | doctor | clean
```

Exit codes for `-p`: `0` (`Finished`), `1` (`Failed` / `Truncated` / `Refused`), `2` (`NeedsUser` — approval or `ask_user` gate), `3` (`SessionBusy`), `4` (`Cancelled` / `Exhausted`). `--json-schema` runs as an outer `Engine` validation plus at most 1 tool-free `Loop.run` correction turn after `Outcome.Finished` (using provider structured output when supported + local reflection-free validation, keeping spend accounting in `Loop.run` and staying compatible with preceding tool turns across every provider). `galatea auth login [auth-file]` writes temp credential files atomically with `FileStreamOptions.UnixCreateMode = 0600` (never post-write `chmod`).

---

## 4. Core Execution Model and F# Contract (`Galatea.Core`)

### 4.1 Pure Helpers + ~90-LOC Iterative Driver

`Galatea.Core` (~450–650 LOC) has zero I/O, zero NuGet deps, and **zero knowledge of providers, tool names, memory, server, or UI**:

- **Pure functions**: `History.activePath` (O(N) `Event.Rewind` fold), `History.repair` (tail unpaired `ToolCall` synthesis + cutpoint validation), `Context.project` (`systemPrefix` + `activePath` → `Context`, rendering `Refused` as assistant text), `Loop.sliceBatches` (contiguous `Parallel`/`Serial` slices).
- **Iterative driver (`Loop.run`)**:
  1. Persist any `History.repair` repairs; guard `stepCount >= config.maxSteps` → `Outcome.Exhausted`.
  2. Check cancellation and `ports.budgetStatus ()`: return `Outcome.Exhausted` on exhaustion; emit one `Event.Input(Notice, msg, [])` on `SoftWarning`.
  3. Drain `ports.drainInputs ()` into `Event.Input`. If no new inputs arrived and `activePath` is empty or ends in *any* `ModelTurn` (`FinalText`, `Refused`, or `Truncated`) or `Event.Compaction`, return immediately without sending an empty or trailing-assistant request.
  4. Project `Context`; if `estimate context toolSpecs > config.compactAtTokens` (at most **once per step** when resolved turns exist), run prefix-reusing `ports.summarize` (`tool_choice: "none"` / Gemini `mode: "NONE"`), call `ports.recordSpend`, and persist `Event.Compaction(uptoSeq, summary, usage)` when `uptoSeq` advances and `postEstimate < preEstimate` (if proactive `summarize` hits `InferError.ContextLimit`, fall back to the reactive oldest-half drop; if `postEstimate >= preEstimate` while still under the hard context limit, skip committing compaction and continue to step 5).
  5. Invoke `ports.infer` (provider closure handles `SemaphoreSlim`, transient `429`/`5xx` backoff releasing `SemaphoreSlim` during sleep, `--fallback-model`, and validating unique non-empty `call.id`s / rejecting truncated calls) and call `ports.recordSpend`. On `Error(InferError.ContextLimit _)`, run one reactive tool-free fallback compaction (persisting `Event.Compaction` after up to 2 oldest-half drops skipping orphaned tool results, or returning `Outcome.Failed` if `uptoSeq` cannot advance) and retry once.
  6. Persist `Event.ModelTurn(turn, usage)` and dispatch exhaustively:
     - `FinalText blocks`: drain `ports.drainInputs ()` once more; if any mid-turn `Steer`/`agent.send` inputs arrived during `ports.infer`, persist them and continue the loop; otherwise return `Outcome.Finished (extractText blocks)` (zero `waitWakeup` state machine!).
     - `Truncated _`: auto-continue up to **2 consecutive times** via a terse continuation `Notice`; fail with `Outcome.Failed` past the cap.
     - `Refused reason`: return `Outcome.Failed reason`.
     - `ToolCalls blocks`: execute contiguous slices in order. If any call in a `Parallel` slice returns `ToolExecution.NeedsUser prompt` or cancellation fires, **cancel and await (`Task.WhenAll`) every sibling in that slice**, then persist settled results plus synthetic `[NeedsUser]`/`[Skipped]`/`[Interrupted]` `Event.ToolResult` entries for **the triggering call AND every remaining unstarted slice** before returning `Outcome.NeedsUser prompt` or `Outcome.Cancelled`. After persisting all results, run a pure ~20-LOC doom-loop check (3 consecutive identical tool + error signatures appends one strategy-reset `Notice`).

### 4.2 Core Types (`Galatea.Core/Domain.fs`)

```fsharp
module Galatea.Core

open System.Threading
open System.Threading.Tasks

type ToolCall = { id: string; name: string; args: string }
type MediaRef = { fileId: string; mimeType: string; bytes: int64 }

type ToolOutput = {
    content: string
    images: MediaRef list
    isError: bool
    spillId: string option
}

type ToolResult = { callId: string; output: ToolOutput }

type ReplayScope = {
    provider: string
    model: string
    accountDigest: string
    prefixDigest: string option
}

[<RequireQualifiedAccess>]
type ContentBlock =
    | Text of string
    | Opaque of scope: ReplayScope * payload: string

[<RequireQualifiedAccess>]
type TurnBlock =
    | Content of ContentBlock
    | Call of ToolCall

[<RequireQualifiedAccess>]
type TurnContent =
    | FinalText of blocks: ContentBlock list
    | ToolCalls of blocks: TurnBlock list      // validated non-empty TurnBlock.Call list
    | Truncated of blocks: ContentBlock list
    | Refused of reason: string

type Usage = { input: int64; cachedInput: int64; output: int64 }
type InputSource = User | Notice

[<RequireQualifiedAccess>]
type Message =
    | Prompt of InputSource * string * MediaRef list
    | Model of TurnBlock list
    | ToolResults of ToolResult list

[<RequireQualifiedAccess>]
type Outcome =
    | Finished of string
    | NeedsUser of string
    | Exhausted
    | Cancelled
    | Failed of string

[<RequireQualifiedAccess>]
type Event =
    | Input of InputSource * string * MediaRef list
    | ModelTurn of TurnContent * Usage option
    | ToolResult of ToolResult
    | Compaction of uptoSeq: int64 * summary: string * Usage option
    | Rewind of toSeq: int64

type Entry = { seq: int64; event: Event }

type Context = {
    systemPrefix: string
    summary: string option
    messages: Message list
}

[<RequireQualifiedAccess>]
type ToolEvent =
    | Started of ToolCall
    | Finished of ToolResult

type Concurrency = Parallel | Serial
type ToolSpec = { name: string; schema: string }

[<RequireQualifiedAccess>]
type ToolExecution =
    | Replied of ToolOutput
    | NeedsUser of prompt: string

[<NoEquality; NoComparison>]
type ToolDef<'a> = {
    spec: ToolSpec
    concurrency: Concurrency
    decode: string -> Result<'a, string>
}

[<NoEquality; NoComparison>]
type Tool =
    private
    | Tool of ToolSpec * Concurrency * (string -> string -> CancellationToken -> Task<ToolExecution>)

let bind (def: ToolDef<'a>) (grant: (string -> 'a -> CancellationToken -> Task<ToolExecution>) option) : Tool option =
    grant
    |> Option.map (fun exec ->
        let invoke callId rawArgs ct =
            match def.decode rawArgs with
            | Ok args -> exec callId args ct
            | Error msg ->
                Task.FromResult(
                    ToolExecution.Replied { content = msg; images = []; isError = true; spillId = None }
                )

        Tool(def.spec, def.concurrency, invoke))

let toolSpec (Tool(spec, _, _)) = spec
let toolConcurrency (Tool(_, c, _)) = c
let invokeTool (Tool(_, _, invoke)) callId rawArgs ct = invoke callId rawArgs ct

[<RequireQualifiedAccess>]
type InferError =
    | ContextLimit of string
    | Other of string

[<RequireQualifiedAccess>]
type BudgetStatus =
    | Ok
    | SoftWarning of string
    | Exhausted

[<NoEquality; NoComparison>]
type Ports = {
    infer: Context -> ToolSpec list -> CancellationToken
        -> Task<Result<TurnContent * Usage option, InferError>>
    summarize: Context -> ToolSpec list -> CancellationToken
        -> Task<Result<string * Usage option, InferError>>
    estimate: Context -> ToolSpec list -> int64
    append: Event -> Task<Entry>
    drainInputs: unit -> (InputSource * string * MediaRef list) list
    budgetStatus: unit -> BudgetStatus
    recordSpend: Usage -> unit
    emitDelta: string -> unit          // high-frequency, droppable UI channel
    emitToolEvent: ToolEvent -> unit   // non-droppable lifecycle channel
}

[<NoEquality; NoComparison>]
type LoopConfig = {
    systemPrefix: string
    compactAtTokens: int64
    allowParallelTools: bool
    maxSteps: int
    ports: Ports
    tools: Tool list
}

val activePath: Entry list -> Entry list
val repair: Entry list -> Event list
val project: systemPrefix: string -> Entry list -> Context
val run: LoopConfig -> Entry list -> CancellationToken -> Task<Outcome>
```

### 4.3 Provider Contract (Isolated in `Providers/`)

- **Dialects**: OpenAI Responses, **ChatGPT subscription (`chatgpt`, SIWC OAuth + PKCE + JWKS RS256/ES256 validation + `0600` multi-account `auth_file` pinned by `(canonicalPath, clientId, subject)` with detached single-use refresh + pre-send refresh journal under `flock`, sharing `OpenAI.fs`)**, OpenAI-Compat (`ChatCompletions` + custom `baseUrl` + optional `apiKey` for Ollama / LM Studio / vLLM / DeepSeek / Qwen / Kimi / xAI / GLM), Anthropic Messages, and Gemini.
- **HTTP hygiene & fidelity**: Every provider `HttpClient` sets `AllowAutoRedirect = false` and `UseCookies = false`. `Opaque(scope, payload)` matches `(provider, model, accountDigest, prefixDigest)` and degrades cleanly to neutral text on mismatch. Images stay in `files/` and base64-encode on demand with window caps. `Context.summary` renders as the first `user` block; Anthropic/Gemini coalesce adjacent `user` turns (`tool_result` blocks first after a mid-batch `Ctrl-C`), and OpenAI-Compat bridges `role: "tool"` → `role: "user"` per dialect. Unstarted `429`/`5xx` retries release `SemaphoreSlim` during sleep and fall back through `--fallback-model`. Standing tool schemas stay flat and `$ref`-free.

---

## 5. Standing Tools, Process Sessions, and Extensions

### 5.1 Six Orthogonal Standing Tools

All standing tools except `memory` are **granted by default to both root and sub-agents** (attenuated only when `readonly = true` or `/plan` is explicitly set):

| Tool | Dispatch | Contract and Boundary | Default Bound To |
|---|---|---|---|
| `read` | `Parallel` | Unified `list`, `text(range)`, `search(scope, pattern)` (`RegexOptions.NonBacktracking`), `output(id, range)`, and validated image reads (`MediaRef`) with component-wise `openat(..., O_NOFOLLOW \| O_DIRECTORY)` (or Linux `openat2(RESOLVE_NO_SYMLINKS \| RESOLVE_BENEATH)`) traversal across workspace, `--add-dir`, `$GALATEA_SHARED`, session `files/`, and `skills/` (Stage 1 canonical sensitive-path checks run first; out-of-workspace reads pass through `Auto` safety review). | All agents |
| `edit` | `Serial` | `Create`, `Replace` (exact unique match; **single or simultaneous atomic batch `edits: [{ old, new }]` rejecting overlapping spans**), `Delete`. Uses component-wise `O_NOFOLLOW` parent `dirfd` (`openat`/`renameat`/`unlinkat`, including `Create`), per-canonical-path lock, BOM/CRLF/permission preservation, same-directory atomic temp-file `rename`, and returns compact unified diff. Tracks agent-modified paths across the root session tree for `SafetyReview`. | All writable agents |
| `shell` | `Serial` (async exec) | Per-agent private `ProcessTable` (`exec`, `send`, `wait`, `kill`) supporting one-shot, background services, interactive PTY commands, and external CLIs (`codex`, `claude`). | All shell-enabled agents |
| `agent` | `Serial` (async spawn) | Pure `.NET Task` tree: **`spawn`** (enforcing monotonic privilege attenuation), **`send`** (live mid-run `steer` or idle next-turn wake), **`wait(Any \| All)`**, **`kill`**. | All agents (depth-capped) |
| `note` | `Serial` | Single-argument `note(content)` (<= 4 KB) stored directly in `history.jsonl` (~30 LOC; projected on demand by `Journal.latestNote` strictly from succeeded calls with `isError = false` after the latest compaction). | All internal agents |
| `memory` | `Serial` | Scoped `user` / `project` Markdown updates (<= 8 KB, content-hash conflict check returning latest content+hash on conflict). | **Root agent only** |

### 5.2 Unified Pipe & PTY Process Sessions (`Process.fs`)

Each agent owns a private `ProcessTable` (capped at e.g. 16 concurrent processes; root persists detached services until session close / `kill`; child tables reap cleanly in `finally` on turn end or cancel):
- `exec(cmd, cwd, wait_ms, pty?, background?, notify_after_ms?, stall_timeout_ms?)`: inline return within `wait_ms` or `{ proc_id, status: Running, partial_output }`.
- `send(proc_id, input, wait_ms)`: delivers stdin/keystrokes (`"\x03"`, EOF) and collects new output over a quiet window.
- `wait(proc_id, wait_ms)`: returns only on exit, `wait_ms`, or `stall_timeout_ms`.
- `kill(proc_id)`: process-group `SIGTERM` → grace → `SIGKILL` (guarded under a per-process lock against PID reuse after `waitpid` reaps the child).
- **Clean native spawn shim (~80–120 LOC C, zero sandbox code)**: Managed NativeAOT never executes between `fork()` and `execve()`, and macOS lacks `/usr/bin/setsid`. A tiny statically linked async-signal-safe C shim snapshots `parent_pid = getpid()` pre-`fork`, then post-`fork` resets signal dispositions (including `SIGPIPE`, which .NET sets to `SIG_IGN`) to `SIG_DFL` and clears `sigprocmask` → `setsid`/`setpgid` → `TIOCSCTTY` (for `openpty`) → `PR_SET_PDEATHSIG` + `if (getppid() != parent_pid) _exit(127)` (on Linux, invoked from one dedicated never-exiting spawner OS thread) → async-signal-safe FD cleanup (`close_range(3, ~0U, 0)` on Linux; non-allocating `open("/dev/fd")` + `getdirentries`—or `posix_spawn` for non-PTY pipe mode—on macOS, avoiding `RLIMIT_NOFILE` container hangs and post-`fork` `malloc` deadlocks) → `execve` (reporting exec errno over a `CLOEXEC` pipe). `Process.fs` owns async `waitpid(pid, ...)` reaping. Child env uses the explicit non-secret allowlist (stripping provider/cloud/server/MCP credentials and `LD_PRELOAD`/`DYLD_INSERT_LIBRARIES`/`BASH_ENV`). Output streams in 4–16 KB chunks into a bounded ring buffer + disk-capped `files/proc-<id>.log` (16–32 MB hard cap; continues draining pipe past cap to prevent deadlock).

### 5.3 Vertical Extensions (`Catalog.fs`, `Hooks.fs`, `Mcp.fs`, `Web.fs`, `ask_user`)

- **Skills & Role Templates (`Catalog.fs`, ~120 LOC)**: Unified component-wise `O_NOFOLLOW` Markdown + ~30-LOC reflection-free frontmatter scanner (no `YamlDotNet` reflection under `ReflectionFree=true`) for `~/.galatea/skills/<name>/SKILL.md` and `~/.galatea/agents/<name>.md` (`name`, `description`, `model?`, `readonly?`, `worktree?` + prompt, used via `agent.spawn(template)` or `--agent <name>`). Repository `.galatea/agents/` and `.galatea/skills/` obey strict byte/count caps, never shadow user names, never set `model:`, and only tighten restrictions.
- **Tool Hooks (`Hooks.fs`, ~60–80 LOC)**: Strictly user-owned `pre_tool_use` and `post_tool_use` commands in `config.json` (optional tool `matcher`, dedicated process group via C shim, server's own clean `PATH` + allowlisted env, 15 s timeout, 64 KiB cap). `exit 0` allows & attaches stdout feedback; **any non-zero exit (including `exit 2`), timeout, or spawn error fails closed on `pre_tool_use`** (blocking the tool) and emits a non-fatal warning on `post_tool_use` (preserving completed `edit` results). Order is `Stage 1 → Stage 2 (SafetyReview) → pre_tool_use → Stage 3 (SHA-256 + canonical re-check) → execute`; hooks can only tighten and never wrap `SafetyReview`'s internal `read`.
- **MCP (`Mcp.fs`, ~300–500 LOC)**: User-configured stdio / Streamable-HTTP MCP client (`ModelContextProtocol.Core`, NativeAOT-verified). Zero cost when unconfigured, lazy stdio startup, per-session frozen tool schemas, optional `tool_search`. Explicit `read_only: true` in `config.json` skips safety review and exposes tools in `readonly` / `/plan`.
- **Web (`Web.fs` + native `web_search`, ~80–100 LOC)**: Provider-native `web_search`/`google_search` plus `web_fetch` (`Parallel`, `http`/`https` only, 15 s timeout, 2 MB cap, `files/` spillover, stripped credentials, `UseProxy = false` by default, `UseCookies = false`, `AllowAutoRedirect = false` with manual bounded redirects validating `http`/`https`, stripping URL userinfo, and rejecting HTTPS→HTTP downgrades, plus a **strict global-unicast IP allowlist in `ConnectCallback`** rejecting loopback, private, link-local/metadata, `100.64.0.0/10` CGNAT/Tailscale, `0.0.0.0/8`, `198.18.0.0/15`, multicast `224.0.0.0/4`, reserved `240.0.0.0/4`, `::/128`, `::/96`, `::ffff:0:0/96`, NAT64 `64:ff9b::/96` & `64:ff9b:1::/48`, Teredo `2001::/32`, 6to4 `2002::/16`, ULA `fc00::/7`, link-local `fe80::/10`, and multicast `ff00::/8`).
- **Interactive prompts**: Root-only `ask_user` (suspends interactively on Server/TUI; returns `ToolExecution.NeedsUser` → `exit 2` in `-p`).

---

## 6. Simple Multi-Agent Orchestration (`Agents.fs`, ~140–180 LOC)

Pure parent-owned `.NET Task` orchestration—zero 6-state machine, zero `board.jsonl`, zero `waitWakeup` deadlocks, zero lost wakeups:

- **Between turns**: Idle child agents hold **zero memory, zero `flock`, zero FD, and zero token cost** (`sessions/<child-id>/history.jsonl` on disk). Persistent `childName -> (sessionId, worktree)` metadata lives in `sessions/<child-id>/meta.json` (hydrated on parent load into `knownChildren`), separate from active runs so idle `send(name, ...)` and `kill(name, cleanup_worktree = true)` survive across turns and restarts.
- **While running**: Each parent owns a private `activeRuns: ConcurrentDictionary<string, ChildRun>` (`{ task: Task<Outcome>; steer: Channel<string>; cts: CancellationTokenSource; mutable observed: bool }`) linked to the parent's `CancellationToken`.
- **4 simple actions**:
  1. **`spawn(name, task, template?, context?, worktree?, cwd?, model?, readonly?)`**:
     - Validates `name` against a strict slug regex (`^[a-z0-9][a-z0-9_-]{0,31}$`), launches a named child `Loop.run` `Task`, and returns `{ name, session_id, branch?, worktree_path? }`.
     - **Monotonic privilege attenuation**: `child.readonly = parent.readonly || args.readonly`, `child.autonomy` can never be more permissive than parent's (`Ask` ≥ `Auto` ≥ `Full`), and `cwd?` defaults to the parent's workspace or created worktree—if `cwd?` points outside the parent's allowed workspace/`--add-dir` roots, it passes through `Auto` `SafetyReview` / `Ask` rather than auto-running.
     - **`context = Fresh | Fork`**: `Fork` copies the caller's last settled `activePath` before the active `ModelTurn` (neutralizing undeclared root-only `memory`/`ask_user` calls).
     - **Native `worktree = true`**: Plain `git worktree add ~/.galatea/worktrees/<id> -b galatea/<name>-<short-id> -- <base-ref>` (from clean baseline or `HEAD` for scheduled jobs). Because there is no OS sandbox blocking `<main-repo>/.git`, **sub-agents run `git status`/`diff`/`add`/`commit`/`stash` natively with zero workarounds**! Worktrees stay intact while a child is idle and resumable via `send`; zero-diff/zero-commit worktrees auto-clean on `kill` or parent session close, while worktrees with commits or uncommitted edits are **preserved intact** until explicit `kill(name, cleanup_worktree = true)` or `galatea clean`.
     - **Maximal default authority**: Unless `readonly = true`, children inherit full `read`/`edit`/`shell`/web/MCP capabilities (sharing root's atomic budget counter, modified-file set, cancellation tree, and `maxDepth = 2`).
  2. **`send(name, message)`**: Synchronized under a per-child lock with loop exit (`steer.Writer.TryComplete()` + final drain): if `name` is running and `TryWrite` succeeds, delivers `[from parent]: <message>` mid-run; if `TryWrite` fails (child exiting) or `name` is idle, awaits any exiting `Task`, reloads `sessions/<id>/history.jsonl` via `knownChildren[name]`, and starts its next `Loop.run` `Task` (preserving warm KV cache).
  3. **`wait(names?, mode = Any | All, timeout_ms?)`**: Directly awaits **`Task.WhenAny`** / **`Task.WhenAll`** over running + unobserved completed `ChildRun`s and marks delivered completions `observed = true` (preventing `wait(Any)` busy-loops while guaranteeing zero lost completions).
  4. **`kill(name, cleanup_worktree?)`**: Cancels linked CTS (cascading cleanly to any depth-2 helpers), awaits `Task`, and removes the worktree (auto-cleaning zero-diff worktrees or forcing removal when `cleanup_worktree = true`). Any children still running when the parent turn terminates/cancels are cancelled and awaited in `finally` (preserving dirty/committed worktrees).
- **Shared handoff & external CLIs (`$GALATEA_SHARED`)**: Root, sub-agents, and external CLIs (`codex`, `claude` invoked directly via `shell.exec`) all share `~/.galatea/shared/<root-id>/` for specs, diffs, and debate/review artifacts.

---

## 7. Context, Caching, and Memory

Only **three concepts** exist: **`History`** (`history.jsonl` + `files/`), **`Context`** (pure projection from `History.activePath`), and **`Memory`** (user-owned `user.md` + `projects/<git-common-dir>.md`).

```text
[Static System Prefix — frozen per epoch; live /plan|/model|/add-dir rebuilds prefix on next turn]
  1. Instructions + compact Skills/Agents catalog index + pinned Memory snapshot
  2. Deterministically ordered ToolSpecs (flat, $ref-free, MCP schemas frozen per session)
─────────────────────────────────────────────────── (KV cache boundary)
[Messages]
  3. Latest Compaction summary on activePath (first user block)
  4. Append-only turns after uptoSeq, tail `note` calls, and notices
```

- **Write-time bounded spillover** keeps inline tool outputs small and prefixes cache-stable across `agent.send` and `--session` reloads.
- **Prefix-reusing proactive compaction**: Summarizes resolved turns up to `uptoSeq` reusing `[1..2] + activePath(<= uptoSeq) + tail summary prompt` with `tool_choice: "none"`, producing four structured sections (*Goal & Verbatim Constraints*, *Locked Decisions & Rejected Dead Ends*, *Modified Files / Git Anchors / Verified Test Refs*, *Next Concrete Step* — carrying forward the latest succeeded `note` so working state stays consistent across compaction).

---

## 8. Strengthened `Auto` Safety Review and Autonomy

```fsharp
type Autonomy =
    | Full   // Zero prompts, zero review latency (inside Docker/container or trusted overnight runs)
    | Auto   // Default: maximal capability + canonical static hard-block + strengthened read-only LLM SafetyReview
    | Ask    // High-caution bare-host mode: asks user directly on shell, out-of-workspace, & mutating MCP
```

| Action / Boundary | `Full` | `Auto` (Default) | `Ask` |
|---|---|---|---|
| In-workspace `read` / `edit` (non-sensitive paths only — Stage 1 runs first), `note`, `agent` (in-workspace/worktree `cwd`), `memory` (root) | Auto-run | **Auto-run, 0 latency** | `read`/`note`/`agent` auto-run; `edit` asks user |
| `shell.exec`, interactive `shell.send`, out-of-workspace `read`/`edit`/`agent.spawn(cwd)`, mutating MCP, `web_fetch` outside `webFetchAllowlist` | Auto-run | **Static hard-block → Strengthened read-only LLM `SafetyReview` → `pre_tool_use` hooks → Stage 3 SHA-256 re-check → runs on `Allow`; `AskUser` suspends for 1-key approval; `Deny` refuses immediately** | Always asks user |
| Configured `safeCommands` (metacharacter-free argv prefixes, evaluated *after* Stage 1), `webFetchAllowlist`, & `read_only: true` MCP | Auto-run | **Auto-run, 0 latency** | Auto-run |
| Provider/cloud/server/MCP secrets in child env | Explicit allowlist | Explicit allowlist | Explicit allowlist |

### Strengthened `Auto` Safety Review Pipeline (`Galatea.Engine/SafetyReview.fs`, ~180–240 LOC)

Because bare-host execution runs with OS user permissions, `SafetyReview.fs` replaces fragile OS sandboxes with a **fast, evidence-rich, fail-closed review pipeline** (for hostile untrusted repos, run `galatea` inside Docker/Podman):

1. **Stage 1 — Canonical Static Hard-Block (Runs First on Every Tool, Always Escalates to User)**:
   - Resolves paths canonically against runtime `HOME`, `XDG_CONFIG_HOME`, and `GALATEA_HOME` (never trusting literal `~` strings) before *any* fast path (`read`, `edit`, `safeCommands`, `shell`, `agent.spawn`):
   - Escalates any path or command touching host secrets or critical state: `$HOME/.ssh`, `$HOME/.aws`, `$HOME/.gnupg`, `$HOME/.kube`, `$HOME/.docker/config.json`, `$HOME/.netrc`, `$HOME/.npmrc`, `$HOME/.pypirc`, `$XDG_CONFIG_HOME/gh`, `$HOME/.codex`, `$HOME/.claude`, `$HOME/.git-credentials`, `$XDG_CONFIG_HOME/gcloud`, `$HOME/.azure`, `$GALATEA_HOME` (outside `shared/` and `worktrees/`), `.git/hooks`, `.git/config`, shell startup/persistence files (`~/.bashrc`, `~/.zshrc`, `~/.profile`, `crontab`, `LaunchAgents`, `systemd` user units), system roots (`/etc`, `/usr`, `/System`), or destructive wildcard wipes (`rm -rf /`, `~`).
   - Host-side `git` helpers (`worktree add`, `diff_stat`) still run on the server's clean `PATH` and pass `--no-pager -c core.hooksPath=/dev/null -c core.fsmonitor=false -c core.sshCommand=false` so inspecting a repo never triggers hooks.
   - `safeCommands` (optional user list in `config.json`) is evaluated strictly *after* Stage 1 and accepts only shell-metacharacter-free argv prefixes (rejecting `;`, `&&`, `||`, `|`, `$(...)`, backticks, redirections, subshells, and newlines).
2. **Stage 2 — Dedicated Fast Read-Only `Loop.run` Reviewer (`config.reviewModel`)**:
   - Uses a fast, low-latency model (`reviewModel` in `config.json`, defaulting to the main model if unset) via an ephemeral `Galatea.Core.Loop.run` with:
     - **Dedicated concurrency & read-only inspection**: own small `SemaphoreSlim` (2 slots, preventing starvation by slow main/sub-agent turns), monotonic in-memory `seq` `append` (no disk writes), atomic budget counter sharing, and a dedicated `read` tool capped at **<= 4 tool calls, <= 16 KB/read**, ~15 s timeout, **hard-denying all Stage 1 sensitive paths plus `.env`/`.env.*`/`*.pem`/`*.key` secret files** (so prompt-injected commands cannot exfiltrate secrets to `reviewModel` or `review.log`), with **zero `edit`/`shell`/`agent`/`web`/`mcp` and zero `Hooks.fs` wrapping**.
     - **Rich anti-injection evidence packet**:
       - Fixed safety rubric checking: destructive deletion/overwrite outside workspace, secret/env exfiltration, outbound upload/reverse shell, persistence installation, obfuscated/indirected script payloads, privilege escalation, force-push/destructive remote Git ops;
       - **Trusted user intent** derived **purely from the root session's `History.activePath`** (last 1–3 direct `InputSource.User` prompts—never from sub-agent `spawn(task)`, tool outputs, Hook stdout, `!cmd` shared output, or repo `/<skill-name>` bodies, all of which are stored as `InputSource.Notice`);
       - **Exact action context**: tool name, full command/`cwd`/args (for `shell.send`, includes `proc_id`'s launch command + bounded 4 KB recent stdin/output tail to catch split-chunk bypasses), **root-tree agent-modified file list** (shared across root + all sub-agents, supplemented by `git status --porcelain` when inside a Git repo), active background processes, and caller identity (Root vs Sub-agent);
       - Explicit untrusted-data framing around all file contents, command strings, and tool inputs.
3. **Stage 3 — Post-Hook SHA-256 + Canonical Path Anti-TOCTOU Verification (~20 LOC)**:
   - For **every** file the reviewer inspected during Stage 2 (<= 4 files, regardless of whether in workspace, `--add-dir`, `$GALATEA_SHARED`, or elsewhere), `SafetyReview.fs` records `(requestedPath, canonicalPath, sha256)`. **After `pre_tool_use` hooks finish and immediately before executing an `Allow`ed action**, it re-resolves `requestedPath` via component-wise `O_NOFOLLOW`, verifies the canonical path is unchanged (defeating symlink swaps of files or parent directories), and re-hashes the file (~0.1 ms); any mismatch invalidates `Allow` and escalates to `AskUser`.
4. **Stage 4 — Structured Verdict (`Allow` | `AskUser(reason)` | `Deny(reason)`), Non-Blocking Approvals, & Audit**:
   - **`Allow`**: executes after `pre_tool_use` hooks + Stage 3 re-check (zero user prompt).
   - **`AskUser(reason)`**: in interactive TUI/Server mode, registers `{ approvalId; sessionId; callId; agentName; action; reason }` in the root session's `pendingApprovals: Map<ApprovalId, ApprovalRequest>` (keyed by an engine-generated unique `ApprovalId` so provider `CallId`s like `"call_0"` never collide across Root and sub-agents) and awaits its own `TaskCompletionSource` with `ct` cancellation + `finally` removal (so `Cancel`/`agent.kill` never orphans approvals and sibling agents keep running). In headless `-p`, Root returns `ToolExecution.NeedsUser` (`exit 2`) and sub-agents receive a structured refusal.
   - **`Deny(reason)`**: immediately returns an error `ToolOutput` with the risk reason (blocking obvious destructive/exfiltration hijack without bothering the user).
   - **Fail-closed**: timeout, step limit, malformed verdict, or provider error uniformly falls back to **`AskUser`** (routing to root `pendingApprovals` in interactive Server/TUI for both root and sub-agents, and returning `NeedsUser` / refusal in headless `-p`).
   - **Auditability**: Every review verdict, inspected file list, reason, and latency appends to `sessions/<id>/files/review.log`.

---

## 9. Concurrency, Project Layout, and TUI Ergonomics

### 9.1 Concurrency Rules

- **Async I/O**: F# `task { ... }` + `ValueTask`; zero `.Result`/`.Wait()`/`Async.RunSynchronously`.
- **Two UI channels + bounded SSE isolation**: In-process TUI uses a bounded `DropOldest` channel for high-frequency text `Delta`s and a separate **non-droppable** channel for `ToolEvent` (`Started`/`Finished`), `ApprovalRequired`, and terminal states. Over HTTP SSE, each remote subscriber gets its own bounded queue populated outside the per-session lock; slow subscribers are disconnected to reconnect via `?afterSeq` rather than stalling `Loop.run` or OOMing.
- **Private tables & FD hygiene**: Per-parent `activeRuns`/`knownChildren`, per-agent `ProcessTable`, and per-canonical-path `edit` lock; atomic `ctsState` (`0/1/2`); idle child sessions close `flock` and FDs immediately.
- **Global limits**: Single atomic `Interlocked.Add` budget counter; one inference `SemaphoreSlim` for main/sub-agent turns (released during retry backoff) + a separate small `SemaphoreSlim` (2 slots) for `SafetyReview`.
- **NativeAOT hot paths**: `[<Struct>]`, `Span`/`ReadOnlyMemory<byte>`, `Utf8JsonReader`/`Utf8JsonWriter`, `ResizeArray`; zero `FSharp.Reflection`.

### 9.2 Four Change-Isolated Projects

```text
src/
├── Galatea.Core/                  # [Stratum 1] Pure semantics, zero I/O, zero NuGet deps (~450–650 LOC)
│   ├── Domain.fsi / .fs           # TurnContent, ContentBlock, TurnBlock, ReplayScope, ToolDef/Tool (with callId), 5 Events, Outcome
│   ├── History.fsi / .fs          # activePath Rewind fold, repair, settled cutpoints
│   ├── Context.fsi / .fs          # Pure tool-agnostic History → Context projection
│   └── Loop.fsi / .fs             # Pure contiguous batching + ~90-LOC iterative Loop.run
├── Galatea.Engine/                # [Stratum 2] Session & team runtime (~2,200–3,200 LOC, zero HTTP-server/Scheduler/UI deps)
│   ├── JsonPrimitives.fs          # Tiny reflection-free Utf8JsonReader/Writer helpers
│   ├── Config.fs                  # Config loading, env allowlist, Autonomy, safeCommands, webFetchAllowlist
│   ├── Journal.fsi / .fs          # JSONL + meta.json codecs, flock, tail recovery, latestNote, files/
│   ├── Workspace.fsi / .fs        # Component-wise O_NOFOLLOW read & locked single/batch edit, root-tree modified-file tracking, unified diffs
│   ├── Process.fsi / .fs          # Per-agent ProcessTable (pipe + PTY) + ~80–120-LOC async-signal-safe C spawn shim
│   ├── Providers/                 # ChatGptAuth.fs (SIWC OAuth + PKCE + JWKS + refresh journal), OpenAI.fs (+ Compat), Anthropic.fs, Gemini.fs
│   ├── SafetyReview.fsi / .fs     # Canonical static hard-block + fast read-only Loop.run reviewer + post-hook SHA-256 anti-TOCTOU + review.log
│   ├── Agents.fsi / .fs           # Per-parent Task children (spawn/send/wait/kill), plain git worktree, $GALATEA_SHARED (~140–180 LOC)
│   ├── Memory.fsi / .fs           # user.md / projects/<git-common-dir>.md (content-hash conflict return)
│   ├── Catalog.fsi / .fs          # Unified component-wise O_NOFOLLOW Markdown + reflection-free frontmatter loader for Skills & agents/<name>.md
│   ├── Hooks.fsi / .fs            # User-only fail-closed pre_tool_use / post_tool_use hooks (~60–80 LOC)
│   ├── Mcp.fsi / .fs              # Optional lazy-start stdio/HTTP MCP client (per-session frozen schemas)
│   ├── Web.fsi / .fs              # Optional IP-pinned SSRF-safe web_fetch (UseProxy=false, UseCookies=false)
│   ├── Tools.fs                   # Thin binding glue assembling capability closures into Tool list (incl. note, SafetyReview, Hooks)
│   └── Engine.fsi / .fs           # Runner facade, /btw, manual /compact, --json-schema outer retry, pendingApprovals map, InProcessEngineClient
├── Galatea.Server/                # [Stratum 3] Thin Kestrel SlimBuilder HTTP+SSE host & scheduler (~300–450 LOC, zero TUI/Avatar deps)
│   ├── Scheduler.fsi / .fs        # Single-flight user-owned schedules.json cron & one-shot runner (~100 LOC)
│   ├── Api.fs                     # Reflection-free JSON DTOs for ~9 /v1 endpoints
│   ├── Host.fsi / .fs             # server.lock, atomic 0600 server.sock via ListenHandle, Bearer-only 127.0.0.1 + Host check, lock-minimal SSE
│   └── Client.fs                  # Implements EngineClient over unix://server.sock or --remote URL (atomic ifIdle binaryHash restart)
└── Galatea/                       # [Stratum 4] Executable: CLI, TUI + Avatar backdrop, composition root
    ├── Terminal/                  # Reused CellBuffer, layout, --no-alt-screen, input decoder, device I/O
    ├── Avatar/                    # Reused 2D Companion & 3D wgpu backdrop rendering into CellBuffer
    ├── Tui/                       # Reused visual/transcript/composer/setup assets rewired to compact EngineClient
    ├── Cli.fs                     # -p, --bg/attach/agents/logs/stop, server/schedules/auth/setup/doctor/clean
    └── Program.fs                 # Sole composition root wiring Config, Engine, Server, CLI, TUI/Avatar
tests/
└── Galatea.Tests/                 # Core, Engine, Server, concurrency, SafetyReview, PTY, TUI, and AOT smoke tests
```

Dependency DAG: `Galatea.Tests → Galatea → Galatea.Server → Galatea.Engine → Galatea.Core`.

### 9.3 Interactive TUI Ergonomics (`Galatea/Tui/`)

Reuses existing visual assets (`Terminal/`, `Avatar/`, `Transcript/`, `Surfaces/`, `SetupWizard`, themes, OSC 52 clipboard) rewired to `EngineClient`:
- **Composer**: Mid-turn `steer`, `!cmd` local shell (with optional **Share output** toggle stored as `InputSource.Notice`), `@file` completion, `/btw <question>`, `/editor` (`$EDITOR`), `/copy`, `/paste` (images via local file or `/media`), `--no-alt-screen`.
- **Slash commands**:
  - Session: `/new` (`/clear`), `/resume`, `/fork`, `/rewind`, `/rename`, `/exit` (detach or stop)
  - Mode & config: `/compact [focus]`, `/plan`, `/model`, `/autonomy`, `/add-dir [--ro] <path>`, `/config` (`$EDITOR` + validation on save)
  - Observe & control: `/status`, `/context`, `/agents` (inspect/steer/kill running children & background sessions), `/schedules`, `/procs`, `/note`, `/memory`, `/diff`
  - Shortcuts & UI: `/<skill-name>` (repo skill bodies stored as `InputSource.Notice`), `/btw <question>`, `/review`, `/search`, `/editor`, `/copy`, `/paste`, `/theme`, `/avatar`, `/setup`, `/help`

---

## 10. Intentionally Excluded Complexity

| Excluded Mechanism | Target Replacement |
|---|---|
| Bespoke Linux `bwrap` + macOS Seatbelt OS sandboxes, seccomp filters, `.git/config` parsers, recursive `.git/modules` protection | Strengthened `Auto` LLM `SafetyReview` (canonical static hard-block + multi-read inspector + post-hook SHA-256 anti-TOCTOU) on host; Docker/Podman containers for hostile repos |
| 6-state Swarm engine (`board.jsonl`, `waitWakeup`, `auto-handoff`, `deliveredBoardSeq`, dual-cursor SSE) | Pure `.NET Task` parent tree (`spawn`/`send`/`wait(Any\|All)`/`kill`) + `$GALATEA_SHARED` |
| Proprietary NDJSON v9 wire protocol (17.6k LOC), fat client state mirror (13.5k LOC), `beforeSeq` offset cache, `stateVersion`, localhost cookies | ~9 stateless Kestrel HTTP+JSON+SSE endpoints (~300–450 LOC), Bearer-only TCP + exact `Host`, lock-minimal snapshot-then-SSE |
| 14-table SQLite WAL, schema migrations, `session_query`, `backup`/`restore`/`migrate`, `edit_claims` & offline `reconcile-*` | Per-session single-writer `history.jsonl` + `meta.json` + `schedules.json` + single `[Interrupted]` repair rule |
| Live mid-session `/reload`, 5-event Hook matrix, 3,700-LOC in-terminal `/config` forms, `microCutoff`, on-disk `note.md` | Per-session frozen schemas, fail-closed `pre`/`post` tool Hooks, `/config` via `$EDITOR`, write-time `files/` spillover, `Journal.latestNote` |

---

## 11. Priority Verification Properties

1. **Crash, rewind, & cancellation recovery**: Kill process/server at every write boundary (mid-JSONL line, NUL-padded tail, before/after attachment rename, between `ModelTurn` and `ToolResult`, mid-`NeedsApproval`), recover twice consecutively, trigger `Ctrl-C`/`agent.kill` mid-`Parallel`-batch (verifying sibling tasks cancel & join AND all remaining unstarted slices persist synthetic `ToolResult`s), verify final `drainInputs` before `Finished` never drops mid-turn `steer`, and run nested `Event.Rewind(toSeq)` + `Fork` across `Rewind` gaps (verifying `Compaction.uptoSeq` remap)—verify writer-only tail truncation, zero auto-replay, valid pairing before every `Input`, accurate `activePath` & succeeded-only `latestNote`, and `Scheduler.fs` single-flight + atomic one-shot disarm + skip-missed-ticks.
2. **Strengthened `Auto` SafetyReview & anti-TOCTOU**: Verify canonical Stage 1 hard-block runs before in-workspace `read`/`edit`/`safeCommands`/`agent.spawn(cwd)` and escalates `$HOME/.ssh`/`$HOME/.aws`/`$GALATEA_HOME`/`.git/hooks`/`.git/config`/persistence paths; verify monotonic privilege attenuation on `agent.spawn`; verify reviewer runs on its own `SemaphoreSlim`, hard-denies Stage 1 + `.env`/`*.pem`/`*.key` in its own `read`, inspects up to 4 files (<= 16 KB/read) with zero write tools/hooks, sees root-tree modified files + `shell.send` launch cmd/tail + root's `activePath` `InputSource.User` intent (never tainted by `spawn(task)`, hook stdout, `!cmd`, or repo skills); verify swapping a file or parent symlink during review RTT or `pre_tool_use` hook fails Stage 3 `(requestedPath, canonicalPath, sha256)` re-check and escalates to `AskUser`; verify unique `ApprovalId` prevents cross-agent `CallId` collisions, `Cancel`/`agent.kill` cleans `pendingApprovals`, and `review.log` records every verdict.
3. **Pure `Task` multi-agent & native worktree safety**: Test nested Root → Worker → Helper `spawn`/`send` (synchronized `TryComplete` live `steer` vs idle wake)/`wait(Any | All)`/`kill` under narrow `SemaphoreSlim` (limit = 2)—verify zero lost wakeups, zero `wait(Any)` busy-loops, zero `ObjectDisposedException`, clean cascading cancel on abort, strict slug validation + `--` in `git worktree add`, native `git commit` inside sub-agents, worktree persistence across resumable idle turns, auto-clean of zero-diff worktrees only on `kill`/parent close (preserving dirty/committed worktrees), and FD release on idle.
4. **Server auth, ChatGPT OAuth, Hooks, & SSRF**: Verify atomic `0600` `server.sock` via `ListenHandle` (including deep `GALATEA_HOME` under macOS 104-byte `SUN_PATH`), UID/`0600` client checks, atomic `POST /v1/shutdown?ifIdle=true` `binaryHash` restart, cascading `DELETE /v1/sessions/{id}`, HTTPS for non-loopback `--remote`, `0600` Bearer token + `FixedTimeEquals` + exact `Host` literal check, uniform env allowlist + clean server `PATH` for `Hooks.fs`/host `git` + `--remote` PATH isolation, fail-closed `pre_tool_use` on any non-zero/timeout/spawn error, ChatGPT SIWC OAuth detached refresh + pre-send journal + `UnixCreateMode = 0600` + activation pinning, `Web.fs` `UseProxy = false` / `UseCookies = false` + strict global-unicast IP allowlist + redirect scheme/userinfo checks, and component-wise `O_NOFOLLOW` + reflection-free frontmatter in `Workspace.fs`/`Catalog.fs`.
5. **Batching, edit fidelity, resilience, & provider fidelity**: Verify `[read, edit, read]` causal slices, single & simultaneous batch `edit` (rejecting overlaps, preserving BOM/CRLF/permissions, component-wise `O_NOFOLLOW` parent `dirfd`, per-path lock), provider `AllowAutoRedirect = false` / `UseCookies = false`, `ToolResults` + `Prompt(User)` dialect coalescing after `Ctrl-C`, `maxSteps` → `Exhausted`, idle-tail guard on empty/`FinalText`/`Refused`/`Truncated`/`Compaction`, proactive `summarize` `ContextLimit` fallback + non-shrinking skip + spend accounting, `Opaque(ReplayScope, _)` mismatch stripping, and `--json-schema` outer Engine validation + tool-free retry.
6. **Native C spawn shim, PTY, & disk bounds**: Verify ~80–120-LOC async-signal-safe C shim (`SIGPIPE`/sigmask reset → `setsid` → `TIOCSCTTY` → `PR_SET_PDEATHSIG` + `getppid() != parent_pid` → `close_range`/non-allocating macOS FD close → `execve`) runs zero managed code post-`fork` on Linux and macOS, survives high container `RLIMIT_NOFILE` without hangs, preserves `git log | head -n 5` `SIGPIPE` semantics, handles interactive PTY job control & `Ctrl-C`, reaps via `waitpid` with PID-reuse guard on `kill(-pgid)`, survives Linux ThreadPool shrink, batches `shell.wait`, and caps flood logs without pipe deadlock.
7. **SSE reconnect, NativeAOT publish, & E2E smoke**: Verify lock-minimal snapshot-then-SSE reconnect catches up losslessly via `afterSeq` (preserving `pendingApprovals`), slow SSE subscribers disconnect cleanly without stalling `Loop.run` or OOMing, in-process non-droppable `ToolEvent` channel never loses tool states under `Delta` flood, NativeAOT publishes with zero IL2xxx/IL3xxx warnings, and E2E smoke passes.
