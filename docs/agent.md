# Agent core

`src/Galatea.Agent` runs Sessions: it stores conversations, builds model requests, evaluates permissions, schedules tasks, and recovers interrupted work. It has no dependency on `Galatea.App`; App supplies model and tool adapters through `HostConfig`.

See [Architecture](../ARCHITECTURE.md) for the design rationale behind these contracts.

## Core types

| type | meaning |
|---|---|
| `Session` | ID, parent and root IDs, child workspace write authority, title, optional root `selector` (a client-facing name for a root Session), `head` message ID, `Settings`, recorded spend, optional budget, `closed` flag, and `createdAt`. |
| `Settings` | An App provider profile, model, reasoning effort, working directory, selected tool names, optional Session instructions, and `PermissionMode`. |
| `Message` | ID, Session ID, parent message ID, timestamp, and `MessageBody`. |
| `MessageBody` | `Input` (source and parts), `Assistant` (one model turn), `Result` (reply to one tool call), `Summary` (compaction boundary), or `Notice` (harness notice). |
| `Source` | `User`, `Agent` (child Session), `Task` (task notification), or `Harness` (named harness hook/function). The model sees the source. |
| `Part` | `Text`, `Image` (a Session file), `Saved` (a Session file with an inline preview), or `TodoList` (the Session's current checklist). |
| `TaskRecord` | One tool call or child agent: call details, `TaskState`, output file path, and timestamps. |
| `TaskState` | `Pending`, `Approved` (queued after approval), `WaitingForPermission` (with reviewed working directory), `WaitingForAnswer`, `Running`, or `Done` with an `Outcome`. |
| `Outcome` | `Returned` parts, `Failed`, `Denied`, `Cancelled` (never started or stopped before start), or `Unknown` (started, result not observed). |
| `TaskReply` | `Finished` outcome, or `Started` with task ID and output file when a task outlives its inline wait. |

Session display state is derived on demand (`Loop.sessionState`) and never stored: `Closed`, `WaitingForUser` (while any task is `WaitingForPermission` or `WaitingForAnswer`), `Running` (while a model step or task is active), or `Idle`.

## Store

`Store` opens three unpooled SQLite connections to `<data>/agent/agent.sqlite` in WAL mode. Scheduling reads and Session observation body reads use separate read-only connections. Writes use a read/write connection. Each connection uses a 10-second busy timeout and serializes its own transactions. Reads run in deferred transactions against a committed snapshot while writes proceed. Writes use immediate transactions with `synchronous = FULL` and foreign keys enabled.

Opening the store takes a shared lock on `store.lock`. Backup and restore require an exclusive lock. The store initializes new databases with SQLite `user_version` 2, migrates `user_version` 1 stores automatically in a write transaction before opening the read-only connections, and refuses incompatible versions without modifying them.

```sql
sessions(id, parent_id, root_id, title, selector, head_id, settings, spent, budget, closed, created_at, needs_recovery, last_activity_at, workspace_write, first_user_id)
messages(seq, id, session_id, parent_id, client_id, client_digest, origin_id, queued, kind, has_error, body, created_at, first_user_id, last_background_id, background_task_id, last_todo_id)   -- UNIQUE(session_id, client_id)
messages_fts(body_text)  -- FTS5 trigram index, rowid = messages.seq
tasks(id, session_id, turn_id, call_id, name, arguments, state, done, output, started_at, finished_at)
```

Key storage operations and invariants:

- **Messages and queues**: `Append` links a message as the new `head`. `Queue` inserts input with `queued = 1` and no parent (used by `Host.Send`, `Host.SendContext`, and background notifications), and `AttachQueued` links queued input under `head` at the start of each loop step. Each Session caps pending client-submitted queued inputs (`queued = 1`, `client_id IS NOT NULL`) at 64, checked after idempotency redelivery; internal `Task`, `Agent`, and channel-isolated inputs are exempt.
- **Idempotency**: Client submissions carry an ID and payload digest. Redelivering the same ID and digest returns the stored message. A receipt for attached input does not trigger another wake. Reusing an ID with a different digest is refused.
- **Traversal**: `Path` walks from `head` back to the latest `Summary`. `ActiveBranch` continues through summaries to the root. `Log` returns every message in arrival sequence order.
- **Queries**:
  - `Observe` reads a Session, its log, and its tasks in one snapshot.
  - Conversation history pagination runs in one SQLite read transaction using a bounded recursive branch query that materializes only the requested page window and its referenced tasks (with bounded batch materialization for filtered searches), excluding hidden isolated (`queued = 2`) inputs from the snapshot watermark.
  - `ObserveSummaries` returns metadata ordered by indexed activity time (falling back to creation time for empty Sessions), including unfinished tasks read together, a preview from the first user input (or, for child Sessions, the initial delegated `Agent` input) on the current branch or queue, and the active branch's latest `TodoList` resolved via `messages.last_todo_id`. The Session stores the attached preview pointer. Each attached message carries its branch preview and `last_todo_id` pointers so rewind, fork, and restart restore both directly. Handshakes and status queries request open Sessions only; listings can include closed Sessions.
  - `ObserveActive` reads metadata plus the active path from the latest `Summary` onward, including ordinary queued input. Host observations capture metadata and message IDs under the scheduling lock and resolve uncached history and preview bodies on a separate reader. The host caches token costs and small first-user previews. It reads larger previews on demand and returns them in full. Live publication uses a prepared or last-known instruction length until the host builds a model request. An uncached Session uses its own instructions for this estimate.
  - `HasUnfinishedTasks`, `DirectChildren`, and `Descendants` use dedicated indexes.
- **Indexing and classification**: Each insert indexes visible body text from `Transcript.formatBody` in the same transaction. Searches can filter `messages.queued = 0` for attached messages. Subtree deletion removes its index rows atomically. Message `kind` classification lets queries pick previews and summaries without decoding full transcripts.
- **Branching and linkage**: Rewind accepts an attached message belonging to the target Session, or an empty head. It updates `last_activity_at` to the new head (or creation time). Fork copies the kept path into a new Session. Child inputs record their initiating turn in `origin_id` (preserved across compaction), and tasks record their issuing assistant turn in `turn_id` plus a `done` flag.
- **Session files and deletion**: Files live under `<data>/agent/sessions/<id>/` in `tasks/<task>.out`, `results/`, and `files/`. Once the subtree is closed, idle, and locked, the host removes Session directories outside its scheduling lock first (continuing across sibling directories on recoverable I/O errors), then commits descendant-before-ancestor row deletion in one transaction. If any directory cannot be removed, closed rows remain addressable so retrying deletion cleans up remaining files and rows. The affected Session IDs remain reserved until cleanup finishes.

## Host startup and recovery

The host holds `supervisor.lock` from before opening `Store` until shutdown and executes all Sessions in that store, including children. See [Background host](configuration.md#background-host) for process lifetimes.

At startup, `Host` queries the partial index on `needs_recovery` to inspect only flagged Sessions. Transactions set `needs_recovery` whenever they create an unfinished task, append a turn with tool calls or a background handle, or rewind onto a branch that may expose unfinished work.

For each flagged Session, recovery loads its active branch, queued notifications, and tasks, then applies these rules atomically:

- `Running` tasks become `Unknown` (except uncommitted `todo` calls, which settle as `Cancelled`). Interrupted child-agent tasks also tell the parent to inspect the child with [`session_query`](#session-query) before calling `agent_send` or spawning another child.
- `Pending`, `Approved` (queued after approval), `WaitingForPermission`, and `WaitingForAnswer` tasks become `Cancelled`.
- Unanswered tool calls on the latest assistant turn receive results from their recorded tasks, or a `Cancelled` result if no task was recorded.
- Any task previously answered with a handle emits a completion notification if the active branch lacks one (preserving notifications already queued).

Recovery clears `needs_recovery` in the same transaction as its repairs. When a Session loop later goes idle, the host clears the flag only if no unfinished tasks or missing results remain. Startup never resumes work automatically; it waits for explicit input.

## Context

`Context.build` assembles a `ModelRequest` from the instruction prefix, offered tool specs (sorted by ordinal name), and the active path from `head` back to the latest `Summary`.

The host freezes the rendered instruction prefix on a Session's first request and reuses it for context estimates. Working-directory or tool selection changes, full compaction, rewind, and Session close invalidate the snapshot. Session instructions are stored in SQLite independently of the message path. Microcompaction preserves the prefix. Full compaction and host recovery rebuild it using the same stored text. Once 256 snapshots are cached, inserting another evicts snapshots for Sessions without an active step.

### Context breakdown

`Host.ContextBreakdown` inspects the active path with the same estimator used for compaction, accounting for the rendered instruction prefix and offered tool schemas. The usable window equals the model's context window minus reserved output, floored at zero.

When no microcompaction cutoff is pinned, the latest positive provider input count from a full, unpinned normal turn committed by this host can anchor the total estimate while that turn remains on the active path. The estimator adds the replayed assistant turn and any later messages. A host restart, binding or tool-catalog refresh, summary, rewind, or pinned cutoff clears that anchor so older full results are estimated structurally until a new unpinned turn establishes a fresh anchor. Category totals always approximate the active request, so rounding and anchoring can make their sum differ slightly from the overall estimate.

Top consumers highlight individual tool results, MCP schema groups by mount prefix, and individual image or saved-text parts (images use a fixed estimate). The breakdown also reports cumulative Session input and output spend, including cache reads and writes; for a root Session, recorded spend includes its descendants.

`Host.PreviewRequest` shares the read-only request assembly used for normal steps and `Host.ContextBreakdown` without freezing a cold prefix, attaching queued input, or triggering compaction. `Context.cacheAudit` scans recorded assistant turns on the attached branch (via a lightweight store projection) to compute latest and overall cache hit fractions and an estimated prior-input shortfall (`max(0, min(previous.input, current.input) - current.cacheRead)`). Comparisons reset at any `Summary`, stored model change, or missing positive `input` count, and differences of 1,024 tokens or fewer are excluded from notable shortfall totals. Missing cache fields decode as zero, and the audit covers persisted conversation assistant turns only (excluding compaction, classifier, and ephemeral calls).

### Microcompaction

When estimated input plus reserved output reaches `contextWindow`, the host tries microcompaction first without calling the model:

1. Keep the last six messages untouched and locate the most recent finished tool result larger than 1,000 characters before them.
2. Build a candidate that replaces oversized finished results through that cutoff with placeholders that query the exact result by `messages.id` with [`session_query`](#session-query). The placeholders keep message IDs, parents, and call IDs. When choosing a cutoff, the newest successful named Skill load per name up to 8,192 characters stays verbatim while earlier copies of the same Skill remain eligible for clearing; an already-pinned prefix preserves its prior decisions.
3. Estimate the candidate from its built contents. Pin the cutoff only when the estimate plus reserved output is strictly below 80% of `contextWindow`. A rejected candidate can be used in the full-compaction request without changing the pinned view.
4. Reuse the pinned cutoff on subsequent steps. A summary, rewind, or close clears the cutoff. SQLite retains the original results.

### Full compaction

Full compaction requests a continuation summary with **Goal**, **Decisions and constraints**, **Progress**, and **Next steps** sections, asking the model to keep exact file paths, identifiers, commands, and key snippets and to reply with text only. The host accepts only a natural completion with nonblank text and no tool calls, suppresses live summary deltas, charges usage for every returned attempt (including discarded fallbacks), and never executes tools or hooks during compaction. On success it appends up to 10 unique recent paths from the path targets reported by tool adapters, deterministically reserves and emits a `Current todo list` JSON section when the branch has ever used [`todo`](#todo-checklist) (`[]` when cleared), deterministically appends budgeted verbatim excerpts for the newest completed exchange (retaining image and saved-text references) and the latest distinct named Skill loads across the attached branch (falling back to saved relative paths or SQL lookup hints for the active branch on overflow), inserts the `Summary` before any trailing inputs, and copies those trailing inputs after it in order.

Proactive compaction and reactive `ContextLimit` recovery run a lean tool-free summary request over the active or failed messages and retry up to twice on unstarted `ContextLimit` errors: first by microcompacting older results if possible, otherwise by dropping the oldest half of the path (skipping any leading orphaned tool results) as long as original messages remain to remove. An assistant-led suffix receives a synthetic harness input before it so the Messages provider receives a user message first. If a normal step hits `ContextLimit` before generation starts, the host compacts once and retries the normal step once.

Clients can also trigger compaction explicitly via `Host.Compact` with optional `focus` text (up to 4 KiB of UTF-8), subject to the same Session and root budget gate as ordinary turns. When supplied, `focus` steers both the prefix-reusing attempt and every lean fallback. When the full prefix-reusing request (frozen instructions, offered tools, current path, summary prompt, and reserved output) fits `contextWindow`, manual compaction attempts that prefix-reusing request first; if it hits an unstarted `ContextLimit` error or returns an unusable turn, it falls back once to the lean tool-free summary and its up-to-two context reductions. A failed compaction appends a notice and preserves the existing history and frozen instruction snapshot.

### Ephemeral side questions

Clients can ask a one-turn side question through `Host.SideQuestion` without mutating the message tree, `head`, frozen instruction snapshot, or pinned `ContextView`. The host admits a side question only when the Session is open and idle with no running step, suspended tool turn, unfinished tasks, pending publication, or queued main work, and reserves the Session's step slot for the call.

The side-question request reuses the Session's effective instructions, offered tools, settings, native replay, and pinned message view, and appends one transient user message carrying the same Session ID and a text-only instruction so provider prompt caches stay warm. The host runs a silent model turn with a 60-second deadline, retries unstarted `RateLimit` and `Unavailable` errors with jittered backoff without emitting main-session `Event.Retry`, bypasses hooks and tool execution, rejects any tool call or unusable reply as a caller-local error, and charges every returned turn's reported usage under the usual Session and root budget gate. Releasing the step slot wakes ordinary queued work and channel routing.

## Loop

Each Session runs at most one model step at a time. Pure loop decisions live in `Loop` and `HostState`; `Host` executes the effects.

1. **Wake**: New input, a task notification, a question answer (`Host.Respond`), or a permission decision wakes the Session. Wakes arriving mid-step are recorded and handled when the step ends.
2. **Attach**: The host first checks for a suspended tool turn. Queued input attaches under `head` after its results commit. If the head does not need a model reply, the Session goes idle.
3. **Budget check**: If the Session's or its root's spend has reached its budget, the host appends `Notice "The Session budget is spent."` and stops. Within a budgeted root subtree, charged provider operations (normal turns, compaction summaries, side questions, and permission classifier calls) serialize across Sessions sharing that root, and `agent`/`agent_send` fail fast once the budget is spent, so at most one admitted charged operation can overshoot. Unbudgeted roots remain concurrent.
4. **Model step**: The host compacts if needed, streams the assistant turn, and publishes deltas.
5. **Retry**: Unstarted `RateLimit` or `Unavailable` errors retry after jittered delays based on 1, 2, 4, 8, and 16 seconds (`0.75x`–`1.25x`, honoring `retryAfter` as a lower bound up to the 60-second cap), publishing `Event.Retry`. Other errors append a notice and stop.
6. **Commit turn**: Before persisting the assistant turn, the host classifies it as a call-free `Natural` completion, a `ToolUse` batch with calls, or an incomplete turn (including `OutputLimit`, `ContextLimit`, `Other`, `ToolUse` without calls, or `Natural` with calls). Incomplete turns retain generated text, visible reasoning, and usage, drop `calls` and opaque `native` replay data (rewriting a contradictory `Natural` stop to `Other`), append an error notice, and stop without executing tools or invoking `Stop` hooks. Token usage always charges the Session (and its root for child Sessions).
7. **Permissions and task slots**: Each tool call evaluates permissions against the settings active when streaming finished and records its task. File, `web_fetch`, shell, Skill, MCP, `room_send`, and `room_read` adapters share `maxTasks` host slots. Excess tasks queue as `Pending`. Built-in coordination, checklist (`todo`, executed inline in-process), and `session_query` tools bypass leaf slots so waiting parents cannot deadlock their children.
8. **Batch execution**: Consecutive `Read`, `Agent`, and `Harness` calls run in a parallel batch; every other call gets its own batch. Earlier batches wait for inline adapters to finish before the next batch starts, while adapters with zero wait (`agent` or `shell` with `background: true`) return handles immediately. The final batch applies each adapter's inline wait before moving long tasks to the background. The host commits one `Result` per call in the assistant's original order. An interrupt records `Cancelled` for skipped calls.
9. **Continue or stop**: A complete tool turn starts another step. A root turn without calls ends the loop once its `Stop` hook passes or reaches its revision limit.

If a call needs user input, the other admissible calls complete their normal batches first. The turn parks with the prompts open. An approved call enters `Approved` and executes after those batches. Approved calls run one at a time and count as active work even while another prompt is waiting for the user. Once all waits settle, the host commits the results together before attaching queued input or making another model request. If tool admission fails after the assistant turn commits, the host cancels uncommitted prompts and pairs every issued call before recording the error notice.

When the tool catalog swaps, the host lets steps, suspended permission turns, and background tasks drain on any adapters they already hold. The drain follows adapters that move from a step to a suspended turn or background task during the swap. Retired mounts close after the last holder finishes. At shutdown, the host releases suspended turns after waiting for active work to stop.

The channel router starts turns on idle Sessions through `Host.SendIsolated` (active or suspended turns return a retryable busy result), and idle-admitted user messages (`Host.SendWhenIdle` with `Source.User`) run under the same turn-isolation lifecycle while attaching directly to `head` so accepted client input survives restart:

- **Admission and deferral**: If ordinary input is already waiting for a step, `SendIsolated` starts that step before accepting a channel turn. Once an isolated turn is admitted, ordinary user input, child reports, and background task notifications stay deferred in the queue (without resetting the active turn's `Stop` hook block count) until the turn finishes or settles approvals; tool results and `Stop` hook retries for the active turn still attach normally.
- **Turn-scoped yield and completion**: A tool can request a turn-scoped yield so the host ends the turn as soon as all paired results commit successfully; errors, background handles, and resumed decisions continue to the model. Completing, interrupting, or closing an attached isolated turn releases its scope, publishes `Event.TurnFinished` after the turn's final committed records and before any next turn begins, and lets deferred queued work or channel wakes proceed (unless a session-wide interrupt stopped the queue).
- **Cleanup**: An unattached Room isolated input (`queued = 2`) is discarded on interrupt, close, or startup recovery, whereas directly attached `SendWhenIdle` user input and ordinary context-only input remain durable.

Tool text results exceeding the inline limit (30,000 UTF-16 code units by default) are saved to a Session file. The preview ends at a Unicode character boundary at or below the smaller of 2,000 code units and the inline limit. Each attachment save reserves a distinct name within the invocation, and each task serializes appends to its own output file. When a background task finishes, the host queues `Input(Task id, …)` with the task ID and outcome (the output path was already given in `TaskReply.Started`) and wakes the Session.

### Controls and deletion

- **Interrupt**: Cancels the active step or open prompts and approved calls in the suspended turn. The host registers step cancellation before enqueueing the worker, appends `Notice "Interrupted."` after pairing any issued calls, and leaves queued input for a later wake. Supplying an optional receipt `MessageId` scopes cancellation to that matching isolated turn (returning a no-op if it already ended or does not match) while still handing off deferred queued input unless a session-wide interrupt also occurred. Background tasks continue.
- **StopTask**: Cancels one task.
- **Close**: Marks the Session and all descendants closed before cancelling their steps and tasks. The host publishes settled tasks and any paired results needed to complete the stored turn. A running effect whose outcome is unknown records the Session closure as its reason. Closed Sessions refuse input, including context-only input, and drop late wakes.
- **Rewind**: Moves `head` back, detaches queued input, cancels unfinished tasks from abandoned turns, and closes children spawned or woken by those turns. Later messages remain in the log. Before starting any task, the host checks that its issuing turn is still on the active branch. Close and rewind both invoke `onSessionCleared`.
- **Metrics**: `Host.RuntimeMetrics()` reports host start time, running and pending leaf counts, and slot capacity. `Host.SessionMetrics(id)` reports steps since last idle and consecutive failed/unknown tool outcomes (reset on tool success, close, rewind, or delete).
- **Delete**: `Host.Delete` checks the target and all descendants. Deleting an open Session, active step, or unfinished task requires `force`, which closes and cancels the subtree and waits up to 5 seconds for work to stop before deleting files and rows. Directories are removed before SQLite rows so a filesystem permission error leaves closed rows retryable without returning `not_found`. The typed refusal distinguishes a missing Session, a subtree that requires force, work that is still stopping, and a retryable storage cleanup error. Deletion clears live host state and calls `onSessionCleared` for every removed ID once committed.

### Lifecycle hooks

`Stop` runs after a root turn with no tool calls. A block adds `hook:stop` harness input and requests another turn, up to three consecutive blocks. New user input, a tool call, or an interrupt resets the count.

App wraps the root tool adapters with tool hooks. See [Execution](execution.md#lifecycle-hooks).

## Permissions

Each tool adapter declares a `ToolKind` and extracts a `Target` (path, command, URL, or none) from its arguments. File tools resolve symbolic links before extracting targets.

| kind | tools |
|---|---|
| `Read` | `read`, `web_fetch` |
| `Edit` | `edit`, `write` |
| `Shell` | `shell` with an offline sandbox, network-enabled sandbox, or (root-only, when enabled) unsandboxed host command target |
| `Agent` | `agent`, `agent_send` |
| `Harness` | `task_stop`, `ask_user`, [`todo`](#todo-checklist), [`session_query`](#session-query), `skill`, `room_send`, `room_read` |
| `External` | MCP tools |

### Rules and matching

Rules live only in user and host configuration—never in project files—and take the form `Tool` or `Tool(pattern)`:

- **Path patterns**: `*` matches within one path segment and `**` crosses segments. `//` anchors an absolute path, `~/` anchors the home directory, and other patterns resolve relative to the working directory.
- **Command patterns**: `*` matches any text. Unquoted `&&`, `||`, `&`, `;`, `|`, and newlines split compound commands; redirections stay with their command.
- **Allow-rule eligibility**: Shell allow rules apply only to offline and network-enabled sandbox targets. Every command part must match. Calls are ineligible for allow rules or suggestions if they contain unclosed quotes, trailing escapes, quoted newlines, unescaped `$` expansions, ANSI-C quoting (`$'...'`), backticks, unquoted grouping delimiters, process substitutions (`<(` or `>(`), here-documents, here-strings (`<<<`), file redirections, or shell compound keywords (`!`, `if`, `for`, `while`, etc.). Descriptor duplications (`2>&1`, `>&2`, `<&0`) remain eligible.
- **Deny and ask matching**: May match any part (including normalized command words and arguments after quote removal, escape processing, and skipping leading assignments or redirections). Dollar syntax outside literal quotes, unrecognized assignment prefixes, groups, here-documents, and substitutions make the call opaque. An opaque call is treated as a possible match for any command-specific deny or ask rule. The rule still follows the mode order below.

URL rules for `web_fetch` match `host[:port][/path*]` with an optional `http://` or `https://` prefix. Without a port they match the scheme's standard port. A `*.example.com` pattern matches subdomains of `example.com`. Rule matching canonicalizes IDN hosts and IP addresses and collapses repeated slashes in paths. Always allow proposes a rule for the scheme, host, and port. Auto reviews the URL, including its path and query.

### Decision order and modes

`Permissions.decide` checks in order:

1. Matching deny rule denies the call in every mode.
2. In `Plan`, edits and shell targets outside the offline sandbox are denied. External tools always require approval.
3. `Bypass` allows the call (except `todo`, which still evaluates explicit ask rules).
4. Matching ask rule prompts the user, except for `ask_user`.
5. Matching allow rule allows the call.
6. The mode default decides:

| mode | default |
|---|---|
| `Auto` (default) | Allow harness and agent calls, offline sandboxed shell, in-scope reads, and workspace edits. Classify other calls. |
| `Ask` | Allow the same in-scope calls. Prompt directly for other calls. |
| `Plan` | Allow in-scope reads, offline read-only shell, and agent and harness calls. Prompt for other calls. |
| `Bypass` | Allow all calls that pass deny rules and the tool's own boundary. |

In-scope reads include the workspace, Session storage, and workspace memory. Workspace edits exclude application data and Git hooks. Network-enabled shell commands, unsandboxed shell commands, and MCP calls are outside the automatic scope.

Plan Sessions expose a read-only tool catalog, refuse writable child delegation, and offer only one-time approval for external-tool prompts. A Session must finish or stop its current turn before switching to Plan, and mode changes refresh the cached instruction prefix. Background work already running keeps its original permissions, while background delegation re-checks the current mode before starting or messaging a writable child.

Asked calls record the reviewed working directory in `WaitingForPermission` and publish `Event.PermissionRequested`. Approval requires that directory to match. The resumed turn receives the settled outcome as the original call's result.

In `Auto` mode, App resolves the configured classifier binding for each review, falling back to the Session model. The classifier reviews the working directory, recent user requests, and the proposed action, including whether a command can use the network or runs unsandboxed as the host user. It reviews risks such as local data disclosure and irreversible external writes. Commands or serialized arguments above 4,096 UTF-16 code units ask the user directly. The host also asks on a block, invalid verdict, exception, or 30-second deadline. Classifier usage charges Session spend.

For "always allow" answers, `Permissions.suggest` generates a URL rule as described above, an absolute path rule (`tool(//path)`), one rule per command part, or the bare tool name. It suggests nothing for unsandboxed targets, ineligible commands or targets containing `*`.

## Delegation

`agent` spawns a child Session with `prompt` as its first input. With no `workdir`, the child shares its parent's directory and can use `read`, `web_fetch`, a read-only offline `shell`, available Skill instructions, and eligible built-in tools (`todo`, `session_query`, `task_stop`, `ask_user`).

A root or writable child can pass `workdir` as an absolute path or a path relative to its own directory. It must name an existing strict descendant. Galatea resolves the parent directory, rejects symbolic links in the delegated path, and refuses paths in the application data directory or in a `.git` directory. The child keeps its canonical binding across follow-ups and restart. It can also use `edit`, `write`, and an offline workspace-write `shell`. File write targets must stay inside that binding and outside protected paths in every permission mode. [Execution](execution.md#workspace-write-sandbox) defines the kernel shell boundary.

Both child tool sets are intersected with the parent's selected tools and the optional `tools` argument. Children inherit `web_fetch` when selected by the parent and permitted by the `tools` argument, subject to the same URL permission rules, classifier review, and approvals. Galatea offers MCP, network-enabled and unsandboxed `shell`, `room_send`, and `room_read` only to root Sessions. Children inherit the parent's model settings, Session instructions, and permission mode. An omitted `workdir` always creates a read-only child. The default maximum depth is 1, so child Sessions cannot receive, bind, or call `agent` or `agent_send` (when `maxDepth` is raised above 1, read-only children remain restricted to read-only delegation).

The caller prepares independent copies, for example with `git clone --shared`, and owns review, integration, and cleanup. Use distinct, independently writable copies for parallel work.

The child runs in the background. When its initial loop finishes, its final assistant text completes the spawning `agent` task, and the parent receives `Input(Task taskId, …)` (prefixed with the child Session ID). Follow-up completions after that task has settled—such as replies to `agent_send` or completions after a host restart—arrive as `Input(Agent child, …)`. A wake that performs no work does not produce a new child report.

`agent_send` posts a follow-up message to a child Session and wakes it. `task_stop` stops any task in the calling Session or its descendants. Child spend also charges the root Session in the same SQLite transaction so one budget covers the whole tree.

## Session query

`session_query` accepts `{"sql":"SELECT ..."}` and runs one read-only SQLite statement against the [store tables](#store): `sessions`, `messages`, `messages_fts`, and `tasks`. Bindings `$session_id` and `$workdir` hold the calling Session's ID and working directory. A query can read across Sessions. The tool is allowed by default in every mode and honors explicit ask and deny rules.

Each query uses a private read snapshot. At most two queries run per Store, with a two-second deadline that includes waiting for a reader. SQL is limited to 16,384 UTF-8 bytes. SQLite limits individual strings, BLOBs and encoded rows to 32 MiB. The single inline JSON result contains `columns`, `rows` (arrays of numbers, strings or nulls), and `truncated`. It holds up to 200 complete rows and fits `HostConfig.inlineChars` (default 30,000 UTF-16 code units), including JSON syntax. Narrow the projection or use `substr` when a large value prevents even the first row from fitting. BLOB results are refused.

Use FTS5 `MATCH` for trigram searches of rendered message text. Use `contains_ci(text, literal)` for short or exact .NET ordinal case-insensitive substrings. The `text REGEXP pattern` operator uses culture-invariant, non-backtracking .NET regex with a 512-character pattern limit and a 100 ms match timeout. Both functions return null for null arguments. Use scalar JSON functions (`json`, `json_valid`, `json_extract`, `json_type`, `json_array_length`, `json_array`, `json_object`, `json_group_array`, `json_group_object`, `->`, `->>`) and the `json_each` and `json_tree` table-valued functions on stored JSON values, such as `json_extract(settings, '$.directory')` for the working directory and `json_extract(spent, '$.input')` for input token usage. Standard read-only functions (`avg`, `date`, `time`, `julianday`, `glob`, `hex`, `char`, `octet_length`, `format`) and window functions (`row_number`, `rank`, `dense_rank`, `lag`, `lead`, `first_value`, `last_value`) are also allowed within the strict SQLite authorizer allowlist. Stored message bodies remain available across summaries and microcompaction.

```sql
SELECT id, kind FROM messages
WHERE session_id = $session_id AND queued = 0 ORDER BY seq DESC LIMIT 20;

SELECT m.id, m.session_id FROM messages_fts JOIN messages m ON m.seq = messages_fts.rowid
WHERE messages_fts MATCH '"timeout" OR "retry"' LIMIT 20;

WITH RECURSIVE branch(id) AS (
  SELECT head_id FROM sessions WHERE id = $session_id
  UNION ALL SELECT m.parent_id FROM messages m JOIN branch b ON m.id = b.id
)
SELECT m.id, m.kind FROM branch b JOIN messages m ON m.id = b.id ORDER BY m.seq DESC;

SELECT session_id, count(*) AS unfinished FROM tasks WHERE done = 0 GROUP BY session_id;
```

## Todo checklist

`todo` accepts `{"items":[{"title":"...","status":"..."}]}` to atomically replace the active Session's checklist (pass `[]` to clear it). It accepts 0 to 12 items, each with a nonblank single-line `title` up to 200 UTF-8 bytes (no control characters or Unicode line/paragraph separators) and a `status` of `pending`, `in_progress`, `done`, `blocked`, or `skipped`. Unknown, duplicate, or malformed keys reject the call atomically without changing the list.

`todo` is a `Harness` built-in available to root and child Sessions in all four modes including `Plan`, honoring explicit `ask` and `deny` rules (even in `Bypass`). It executes inline in-process without consuming leaf task slots, commits `Part.TodoList`, updates `messages.last_todo_id` on the branch so rewind, fork, and restart stay branch-consistent, and never alters the frozen instruction prefix.

## Questions

`ask_user` accepts a `question` (up to 8,000 characters) and up to 6 `options` (up to 60 characters each); users can always answer freely. A matching deny rule blocks the call, while ask rules are bypassed so the question opens directly.

The task enters `WaitingForAnswer`, and the Session parks once the other calls finish their normal batches. `Host.Respond` settles the call as `Returned "The user answered: …"`. The next request receives the answer as the original tool result. Crash recovery cancels open questions.

## Events

`HostConfig.publish` receives live `Event` values: `MessageAppended`, `Delta` (streamed text or visible reasoning with the model request's branch anchor), `TaskChanged`, `PermissionRequested`, `Retry`, `SessionChanged`, and `TurnFinished` (marking completion of an attached isolated turn by originating input receipt). Events report committed facts and live progress; storage remains the source of truth.

## Host configuration

| field | default | meaning |
|---|---|---|
| `model` | — | Resolves a `ModelAdapter` for a Session's settings. |
| `toolSnapshot` | `ToolSnapshot.defaults tools` | Supplies the current `ToolSnapshot` (`tools`, `planTools`, `childTools`, `writableChildTools`). Core automatically adds `agent`, `agent_send`, `task_stop`, `ask_user`, `todo`, and `session_query` (excluding `agent` and `agent_send` at `depth >= maxDepth`), and excludes Edit adapters in Plan. |
| `retainedResult`, `retentionHeading` | none; `"Pinned tool results:"` | Identifies tool calls whose results stay pinned across compaction and names the retention section. |
| `instructions` | empty | Builds the instruction prefix for a Session. |
| `childDirectory` | refuse | Resolves and validates an explicit child directory. |
| `stop` | no-op | Accepts a completed root turn or returns feedback for another step. |
| `allowUnsandboxed` | `true` | Supplies the current `permissions.allow_unsandboxed` switch at admission and launch. |
| `rules` | none | Supplies current permission rules on each decision. |
| `permissionScope` | `Ok` (no extra protected or readable paths) | `Galatea.App` overrides this to protect application data and `<workdir>/.git/hooks` and grant read access to the workspace memory directory. |
| `classifier` | none | `Auto` mode classifier; without one, `Auto` asks. |
| `clock` | UTC system clock | Time source for timestamps, retries, and metrics. |
| `home` | user home directory | Base path for `~/` permission patterns. |
| `publish` | no-op | Callback receiving live `Event` notifications. |
| `contextWindow`, `reservedOutput` | 200,000; 32,000 | Compaction threshold inputs. |
| `maxTasks` | 16 | Concurrent leaf tool slots per host. |
| `maxDepth` | 1 | Maximum child agent nesting depth. |
| `inlineChars` | 30,000 | Inline tool result size limit (including `session_query`). |
| `retryDelays` | 1, 2, 4, 8, 16 s | Backoff schedule for unstarted transient provider errors. |
| `classifierTimeout` | 30 s | Deadline for one `Auto` classifier request. |
| `onSessionCleared` | no-op | Releases adapter state on Session close, rewind, or delete. |

## Backup

`Backup.create` copies the SQLite database via the SQLite backup API along with all Session directories. `Backup.restore` copies a backup into a store directory. Backup opens the store read/write under the exclusive lock so SQLite can recover a hot WAL left by a crash. Restore reads the archive read-only. Both require an absent or empty destination, refuse overlapping source and destination paths, and fail while any host holds the store open.
