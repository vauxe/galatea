# Agent core

`src/Galatea.Agent` runs Sessions: it stores conversations, builds model requests, evaluates permissions, schedules tasks, and recovers interrupted work. It has no dependency on `Galatea.App`; App supplies model and tool adapters through `HostConfig`.

See [Architecture](../ARCHITECTURE.md) for the design rationale behind these contracts.

## Core types

| type | meaning |
|---|---|
| `Session` | ID, lineage (`Root` with optional selector, or single-level `Child` with its `Root` parent and initiating `origin` turn ID), title, `head` message ID, `Settings`, recorded spend, optional budget, `closed` flag, and `createdAt`. |
| `Settings` | An App provider profile, optional `profile` name, `rawPrompt` flag, model, reasoning effort, `Workspace`, `extraDirs` (up to 16 additional `ReadOnly` or `ReadWrite` directories for root Sessions), selected tool names, optional Session instructions, and `PermissionMode`. |
| `Workspace` | `None` (no directory, no file/shell tools), `Dir` (`path` and `ReadOnly` or `ReadWrite`), or `Worktree` (host-managed `WorktreeRef` with `id`, `repoRoot`, `path`, `baseCommit`, and `WorkspaceAccess`: `ReadWrite` for the exclusive owner or `ReadOnly` for a borrowed blind-review mount). |
| `Message` | ID, Session ID, parent message ID, timestamp, and `MessageBody`. |
| `MessageBody` | `Input` (source and parts), `Assistant` (one model turn), `Result` (reply to one tool call), `Summary` (compaction boundary), or `Notice` (harness notice). |
| `Source` | Flat four-way provenance: `User` (direct human input, the sole trusted input for the `Auto` classifier), `Peer` (`Session` or `Group` collaboration input), `Task` (background task settlement), or `System` (named host/hook input). The model sees the source. |
| `Part` | `Text`, `Image` (a Session file), `Saved` (a Session file with an inline preview), `Diff`, or `TodoList` (the Session's current checklist). |
| `TaskRecord` | One finite tool invocation: call details, `TaskState`, optional structured `TaskFacts`, output file path, and timestamps. |
| `TaskFacts` | Host-recorded execution facts stored atomically with the task outcome: `Shell` (`exitCode`, `timedOut`). Child Sessions and managed worktrees are tracked authoritatively in `sessions` and `worktrees`. |
| `TaskState` | `Pending`, `Approved` (queued after approval), `WaitingForPermission` (with reviewed working directory), `WaitingForAnswer`, `Running`, or `Done` with an `Outcome`. |
| `Outcome` | `Returned` parts, `Failed`, `Denied`, `Cancelled` (never started or stopped before start), or `Unknown` (started, result not observed). |
| `TaskReply` | `Finished` outcome, or `Started` with task ID and output file when a task outlives its inline wait. |

Session display state is derived on demand (`Loop.sessionState`) and never stored: `Closed`, `WaitingForUser` (while any task is `WaitingForPermission` or `WaitingForAnswer`), `Running` (while a model step or task is active), or `Idle`.

## Store

`Store` opens three unpooled SQLite connections to `<data>/agent/galatea.sqlite` in WAL mode. Scheduling reads and Session observation body reads use separate read-only connections. Writes use a read/write connection. Each connection uses a 10-second busy timeout and serializes its own transactions. Reads run in deferred transactions against a committed snapshot while writes proceed. Writes use immediate transactions with `synchronous = FULL` and foreign keys enabled.

Opening the store takes a shared lock on `store.lock`. Backup and restore require an exclusive lock. Only an empty database with no user objects can be initialized at SQLite `user_version` 4. Opening an existing store checks its version (rejecting earlier and unknown future versions without modification), SQLite integrity, foreign keys and Session lineage before enabling WAL. It verifies that every child references an existing `Root` parent (`root_id = parent_id`) and every `group_members` row references an existing `Root` Session. If `galatea.sqlite` is absent while legacy `agent.sqlite` or `channels.sqlite` exists in the same store directory, opening fails rather than mixing legacy `sessions/` files with a new database.

```sql
sessions(id, parent_id, root_id, origin_turn_id, title, selector, head_id, settings, worktree_id, workspace_path, workspace_access, extra_dirs, spent, budget, closed, auto_close, created_at, parent_reported_id, needs_recovery, last_activity_at, first_user_id, activated_tools)
session_cleanup(id)
messages(seq, id, session_id, parent_id, client_id, client_digest, origin_id, queued, kind, has_error, body, created_at, first_user_id, last_background_id, background_task_id, last_todo_id)   -- UNIQUE(session_id, client_id)
messages_fts(body_text)  -- FTS5 trigram index, rowid = messages.seq
tasks(id, session_id, turn_id, call_id, name, arguments, state, done, output, facts, started_at, finished_at)
worktrees(id, owner_session_id, repo_root, path, base_commit, state, diff_summary, created_at, updated_at)
groups(id, title, archived, created_at, updated_at, agent_hops)
group_members(group_id, session_id, handle, position, is_coordinator, muted, delivered_seq, joined_at)  -- UNIQUE(session_id), UNIQUE(group_id, handle), UNIQUE(group_id, position), partial unique index on is_coordinator = 1
group_messages(seq, id, group_id, sender_kind, session_id, handle, content, created_at, post_id, post_digest)
group_wakes(input_id, group_id, session_id, kind, trigger_seq, attached_seq, created_at)
group_positions(group_id, last_position, last_speaker_position)
```

Key storage operations and invariants:

- **Session deletion**: The Host commits removal of the Session records and queues their directory IDs in the same transaction. Cleanup retries on restart and after subsequent deletions. A queued ID stays reserved until its directory is gone. Backups omit these directories.
- **Messages and queues**: `Append` links a message as the new `head`. `Queue` inserts input with `queued = 1` (boolean `0` or `1`) and no parent (used by `Host.Send`, `Host.SendContext`, and background notifications), and `AttachQueued` links queued input under `head` at the start of each loop step. Each Session caps pending client-submitted queued inputs (`queued = 1`, `client_id IS NOT NULL`) at 64, checked after idempotency redelivery; internal `Task` and `Peer` notifications are exempt. Direct `Send`, `SendWhenIdle`, `SendContext`, and `SideQuestion` refuse Sessions that currently belong to a Group.
- **Idempotency**: Client submissions carry an ID and payload digest. Redelivering the same ID and digest returns the stored message. A receipt for attached input does not trigger another wake. Reusing an ID with a different digest is refused. Human Group posts normalize their dispatch payload and compute one authoritative digest in `StoreGroups`.
- **Traversal**: `Path` walks from `head` back to the latest `Summary`.
- **Queries**:
  - `Observe` reads a Session, its log in arrival sequence order, and its tasks in one snapshot.
  - Conversation history pagination runs in one SQLite read transaction using a bounded recursive branch query that materializes only the requested page window and its referenced tasks (with bounded batch materialization for filtered searches).
  - Session listings rank states before ordering by indexed activity time, which falls back to creation time for empty Sessions. Entries include unfinished tasks, a preview from the first user input (or, for child Sessions, the initial delegated `Peer(Session _)` input) on the current branch or queue, and the active branch's latest `TodoList` resolved via `messages.last_todo_id`. The Session stores the attached preview pointer. Each attached message carries its branch preview and `last_todo_id` pointers so rewind, fork, and restart restore both directly. Handshakes and status queries report open Sessions. Listings can include closed Sessions.
  - Host observations capture metadata and message IDs under the scheduling lock and resolve uncached history and preview bodies on a separate reader. The host caches token costs from the latest `Summary` onward, including ordinary queued input, and small first-user previews. It reads larger previews on demand and returns them in full. Live publication uses a prepared or last-known instruction length until the host builds a model request. An uncached Session uses its own instructions for this estimate.
  - `HasUnfinishedTasks` and `DirectChildren` use dedicated indexes.
- **Indexing and classification**: Each insert indexes visible body text from `Transcript.formatBody` in the same transaction. Searches can filter `messages.queued = 0` for attached messages. Subtree deletion removes its index rows atomically. Message `kind` classification lets queries pick previews and summaries without decoding full transcripts.
- **Branching and linkage**: Rewind accepts an attached message belonging to the target Session, or an empty head. It updates `last_activity_at` to the new head (or creation time). Fork copies the kept path into a new Session. Child inputs record their initiating turn in `origin_id` (preserved across compaction), and tasks record their issuing assistant turn in `turn_id` plus a `done` flag.
- **Session files**: Files live under `<data>/agent/sessions/<id>/` in `tasks/<task>.out`, `results/`, and `files/`. See **Session deletion** above for deferred directory cleanup and ID reservation.

Group wake delivery uses two Store snapshots. The host reads the eligible wake, roster, reader workspace and candidate worktrees, then probes repository and path access with the turn's cancellation token. The write transaction checks those facts again before appending the input and advancing the delivery cursors. A changed candidate leaves the wake available for scheduling again.

Session listings rank and filter Session keys and unfinished task states before fetching page details. The store batches task records, memberships and worktrees for the selected Sessions. If a commit changes the SQLite data version between reads, the host recalculates the page from one read transaction. Cold observation loads missing queued messages in one ordered batch.

## Host startup and recovery

The host holds `supervisor.lock` from before opening `Store` until shutdown and executes all Sessions in that store, including children. See [Background host](configuration.md#background-host) for process lifetimes.

At startup, `Host` queries the partial index on `needs_recovery` to inspect only flagged Sessions. Transactions set `needs_recovery` whenever they create an unfinished task, append a turn with tool calls or a background handle, or rewind onto a branch that may expose unfinished work.

For each flagged Session, recovery loads its active branch, queued notifications, and tasks, then applies these rules atomically:

- `Running` tasks become `Unknown` (except uncommitted `todo` calls, which settle as `Cancelled`).
- `Pending`, `Approved` (queued after approval), `WaitingForPermission`, and `WaitingForAnswer` tasks become `Cancelled`.
- Unanswered tool calls on the latest assistant turn receive results from their recorded tasks, or a `Cancelled` result if no task was recorded.
- Any task previously answered with a handle emits a completion notification if the active branch lacks one (preserving notifications already queued).

Recovery clears `needs_recovery` in the same transaction as its repairs. After task and Group-wake recovery, `RecoverPrivateChildren` scans child Sessions in a single pass before mutating any parent: any open child (or `auto_close = 1` child closed before reporting) whose saved terminal `Assistant` or `Notice` head has not yet been delivered (`head_id <> parent_reported_id`) closes and transitions any owned `active`/`creating` worktree to `sealed` when `auto_close = 1` and still open, then delivers that saved reply onto its open on-branch `Root` parent; any open child interrupted mid-turn (with queued input or a head requiring a model step and `head_id <> parent_reported_id`) attaches queued input, appends a terminal interruption `Notice`, and delivers one `Source.Peer(PeerOrigin.Session child)` interruption report onto its open on-branch `Root` parent (never auto-closing interrupted children on startup). Both cases advance `parent_reported_id` so repeated restarts are strictly idempotent without replaying model calls. When a Session loop later goes idle, the host clears `needs_recovery` only if no unfinished tasks or missing results remain. Startup never resumes work automatically; it waits for explicit input.

## Context

`Context.build` assembles a `ModelRequest` from the instruction prefix, offered tool specs (sorted by ordinal name), and the active path from `head` back to the latest `Summary`.

The host freezes the rendered instruction prefix on a Session's first request and reuses it for context estimates. Working-directory, `extraDirs`, or tool selection changes, full compaction, rewind, and Session close invalidate the snapshot. Session instructions are stored in SQLite independently of the message path. Microcompaction and `memory` tool writes preserve the frozen prefix. Full compaction and host recovery rebuild it using the same stored text and latest project memory. Once 256 snapshots are cached, inserting another evicts snapshots for Sessions without an active step.

### Context breakdown

`Host.ContextBreakdown` inspects the active path with the same estimator used for compaction, accounting for the rendered instruction prefix and offered tool schemas. The usable window equals the model's context window minus reserved output (capped by known `maxInput`), floored at zero.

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

The side-question request reuses the Session's effective instructions, offered tools, settings, native replay, and pinned message view, and appends one transient user message carrying the same Session ID and a text-only instruction so provider prompt caches stay warm. The host refuses side questions for any Session that currently belongs to a Group. The host runs a silent model turn with a 60-second deadline, retries unstarted `RateLimit` and `Unavailable` errors with jittered backoff without emitting main-session `Event.Retry`, bypasses hooks and tool execution, rejects any tool call or unusable reply as a caller-local error, and charges every returned turn's reported usage under the usual Session and root budget gate. Releasing the step slot wakes ordinary queued work.

## Loop

Each Session runs at most one model step at a time. Pure loop decisions live in `Loop` and `Scheduling`, `SessionCoordinator` owns live scheduling state, and `Host` executes the effects.

1. **Wake**: New input, a task notification, a question answer (`Host.Respond`), or a permission decision wakes the Session. Wakes arriving mid-step are recorded and handled when the step ends.
2. **Attach**: The host first checks for a suspended tool turn. Queued input attaches under `head` after its results commit. If the head does not need a model reply, the Session goes idle.
3. **Budget check**: If the Session's or its root's spend has reached its budget, the host appends `Notice "The Session budget is spent."` and stops. Within a budgeted root subtree, charged provider operations (normal turns, compaction summaries, side questions, and permission classifier calls) serialize across Sessions sharing that root, and `agent_spawn`/`agent_send` fail fast once the budget is spent, so at most one admitted charged operation can overshoot. Unbudgeted roots remain concurrent.
4. **Model step**: The host compacts if needed, streams the assistant turn, and publishes deltas.
5. **Retry**: Unstarted errors marked retryable by the adapter (rate limits and outages by default) retry after jittered delays based on 1, 2, 4, 8, and 16 seconds (`0.75x`–`1.25x`, honoring the full `retryAfter` within the 60-second wait budget), publishing `Event.Retry`. A longer server cooldown stops automatic retries and the error includes the requested wait. Other errors append a notice and stop.
6. **Commit turn**: Before persisting the assistant turn, the host classifies it as a call-free `Natural` completion, a `ToolUse` batch with calls, or an incomplete turn (including `OutputLimit`, `ContextLimit`, `Other`, `ToolUse` without calls, or `Natural` with calls). When a turn carries a `responseSchema` (`--json-schema`), live deltas are suppressed and a call-free `Natural` reply is validated against the local zero-reflection JSON Schema validator before commit; on mismatch and within budget, the host retries correction at most once via `Source.System "json-schema"` before failing the turn without committing invalid output. Incomplete turns retain generated text, visible reasoning, and usage, drop `calls` and opaque `native` replay data (rewriting a contradictory `Natural` stop to `Other`), append an error notice, and stop without executing tools or invoking `Stop` hooks (when `responseSchema` is set, an incomplete turn charges usage and appends its error notice without persisting partial non-JSON text as an assistant message). Token usage always charges the Session (and its root for child Sessions).
7. **Permissions and task slots**: Each tool call evaluates permissions against the settings active when streaming finished and records its task. File, `web_fetch`, shell, Skill, and MCP adapters share `maxTasks` host slots. Excess tasks queue as `Pending` and start in admission order when a slot opens. Only running leaf workers acquire a slot and a cancellation source. Built-in coordination (`agent_spawn`, `agent_send`, `agent_manage`, `task_stop`, `ask_user`, `group_post`, `group_read`), checklist (`todo`, executed inline in-process), and `session_query` tools bypass leaf slots so waiting parents cannot deadlock their children. Group posts (`group_post`) and private-child control mutations (`agent_manage`, `agent_send`) run sequentially in call order and defer later ordered mutations across open permission prompts.
8. **Batch execution**: Consecutive concurrency-safe `Read`, `ReadWithoutWorkspace`, `Agent` (`agent_spawn`), and `Harness` calls run in a parallel batch; every other call (including `agent_send`, `agent_manage`, and `group_post`) gets its own sequential batch. Earlier batches wait for inline adapters to finish before the next batch starts, while adapters with zero wait (`shell` with `background: true`) return handles immediately. Within a parallel batch, the host admits up to `max(1, maxTasks)` leaf calls at a time and admits the next leaf as soon as one returns an inline reply or background handle. Built-in calls in the same batch bypass this limit. Each adapter in the final batch measures its own inline wait from the start of that batch, including time spent waiting for admission. The host commits one `Result` per call in the assistant's original order. An interrupt records `Cancelled` for skipped calls.
9. **Continue or stop**: A complete tool turn starts another step. A root turn without calls ends the loop once its `Stop` hook passes or reaches its revision limit.

If a call needs user input, the other admissible calls complete their normal batches first. The turn parks with the prompts open. An approved call enters `Approved` and executes after those batches. Approved calls run one at a time and count as active work even while another prompt is waiting for the user. Once all waits settle, the host commits the results together before attaching queued input or making another model request. If tool admission fails after the assistant turn commits, the host cancels uncommitted prompts and pairs every issued call before recording the error notice.

When the tool catalog swaps, the host lets steps, suspended permission turns, and background tasks drain on any adapters they already hold. The drain follows adapters that move from a step to a suspended turn or background task during the swap. Retired mounts close after the last holder finishes. At shutdown, the host releases suspended turns after waiting for active work to stop.

Idle-admitted standalone user messages (`Host.SendWhenIdle` with `Source.User`) attach directly to `head` under a client turn receipt until the host publishes `Event.TurnFinished`, deferring later queued input until that turn completes.

Group wake turns run directly inside `Host`:

- **Atomic claim and turn destination**: When a Group member Session is idle at a turn boundary, `Host` fairly alternates between ordinary `queued = 1` work (background `Source.Task` or private child completions, which keep a private destination and never auto-publish to the Group or touch `group_wakes`) and eligible `group_wakes` rows. Claiming a wake reads contiguous unread `group_messages` (ensuring `trigger_seq` is included within the 64-message / 64 KiB budget with an explicit omission marker when earlier notes exceed the window), advances `delivered_seq` only through the highest included sequence, inserts the single neutral `Source.Peer(PeerOrigin.Group _)` input directly at `queued = 0` under `wake.input_id`, sets `attached_seq`, and discharges only parallel wakes covered by `trigger_seq <= delivered_seq` while leaving newer wakes pending.
- **Terminal yield and settlement**: A successful `group_post(wait = true)` or private delegation yield settles its Group wake in the tool-result transaction. A natural Group turn (`StopReason.Natural`) commits its Assistant message and wake settlement in one transaction. If no `group_post` succeeded, it publishes any non-empty final text to `group_messages` with an idempotent turn-derived `post_id` in that transaction. Failed `group_post` calls never suppress final auto-posting. Failures, interrupts, mutes, removals, archives, rewinds, or closes cancel affected wakes.
- **Startup recovery**: Attached `group_wakes` rows (`attached_seq IS NOT NULL`) settle as interrupted (emitting an idempotent recovery notice keyed by `input_id`) without replaying side effects, while unstarted pending rows (`attached_seq IS NULL`) resume cleanly. Group turns skip `Stop` hooks. Group members are always `Root` Sessions (`parent_id IS NULL`), and `Host.EditPreparedGroup` invalidates cached instructions and `/context` anchors only for members whose Group-tool eligibility changes (preserving caches across Coordinator-only edits and for unaffected peers).

Tool text results exceeding the inline limit (30,000 UTF-16 code units by default) are saved to a Session file. The preview ends at a Unicode character boundary at or below the smaller of 2,000 code units and the inline limit. Each attachment save reserves a distinct name within the invocation, and each task serializes appends to its own output file. When a background task finishes, the host queues `Input(Task id, …)` with the task ID and outcome (the output path was already given in `TaskReply.Started`) and wakes the Session.

### Controls and deletion

- **Interrupt**: Cancels the active step or open prompts and approved calls in the suspended turn. The host registers step cancellation before enqueueing the worker, appends `Notice "Interrupted."` after pairing any issued calls, and leaves queued input for a later wake. Supplying an optional receipt `MessageId` scopes cancellation to that matching isolated turn (returning a no-op if it already ended or does not match) while still handing off deferred queued input unless a session-wide interrupt also occurred. Background tasks continue.
- **Close**: Marks the Session and all descendants closed, transitions any owned managed `Worktree` to `Sealed` in the same SQLite transaction so writes stop immediately across restarts, cancels steps and tasks, and seals owned worktrees once writers exit. If `sealWorktree` reports a completely clean zero-change checkout (no modified, untracked, or ignored files and `HEAD` at `baseCommit`) with a closed owner and zero open borrowers (including overlapping open `Workspace.Dir` Sessions), the host automatically transitions the worktree through `ReclaimPending` to `Reclaimed` and removes the physical checkout while retaining the SQLite audit row; otherwise the worktree remains `Sealed` with its `diffSummary`. The host publishes settled tasks, any paired results needed to complete the stored turn, and `SessionChanged` once sealing finishes. A running effect whose outcome is unknown records the Session closure as its reason. Closed Sessions refuse input, including context-only input, and drop late wakes.
- **Rewind**: Moves `head` back, detaches queued input, cancels unfinished tasks from abandoned turns, closes open children spawned or woken by those turns (sealing or auto-reclaiming those abandoned closed children's owned worktrees while keeping an open rewound Session's own worktree `Active`), and suppresses pending reports (`parent_reported_id = head_id`) for every abandoned child including already-closed auto-closing children still sealing. Later messages remain in the log. Rewinding an open private child updates `parent_reported_id` to match the rewound terminal or empty head. Before starting any task, the host checks that its issuing turn is still on the active branch.
- **Apply worktree**: `Host.ApplyWorktree` applies a `Sealed` managed worktree's non-ignored changes (including commits beyond `baseCommit`, force-staged files, and untracked files, refusing submodule gitlinks, dirty targets, managed worktree targets, and conflicts) cleanly as unstaged working-tree edits into a same-repository target directory, serialized per worktree in `HostWorktrees` alongside sealing, reclaiming, and deletion. With `reclaim = true`, the host verifies owner closure and zero open borrowers up front before touching the target and reclaims the checkout to `Reclaimed` afterward.
- **Reclaim worktree**: `Host.ReclaimWorktree` reclaims one `Sealed`, `ReclaimPending`, or ownerless managed worktree checkout without deleting its owning Session or conversation history, serialized per worktree in `HostWorktrees` alongside sealing, applying, and deletion. It refuses active owned worktrees, open owners, and worktrees with open borrowers (including overlapping open `Workspace.Dir` Sessions), supports an optional locked pre-removal verification guard (rolling `ReclaimPending` back to `Sealed` on rejection), transitions successful removals to `Reclaimed` while keeping `diffSummary`, and stays tracked in `Busy()` and `WhenIdle` through `SessionChanged` publication.
- **Metrics**: `Host.RuntimeMetrics()` reports host start time, running and pending leaf counts, and slot capacity. `Host.SessionMetrics(id)` reports steps since last idle and consecutive failed/unknown tool outcomes (reset on tool success, close, rewind, or delete).
- **Delete**: `Host.Delete` checks the target and its children. Deleting an open Session, active step, or unfinished task requires `force`, which closes and cancels the subtree and waits up to 5 seconds for work to stop. The host reclaims owned worktrees before deleting Session records, skipping worktrees already in `Reclaimed` and refusing if an open Session outside the subtree borrows a worktree. A failed worktree removal leaves the closed Session and pending worktree reclamation available for retry. Once Session record removal and directory cleanup intent commit together, the host clears the live state and attempts the directory cleanup. Failed directory cleanup follows the retry rules in [Store](#store).

### Lifecycle hooks

`Stop` runs after a root turn with no tool calls. A block adds `hook:stop` harness input and requests another turn, up to three consecutive blocks. New user input, a tool call, or an interrupt resets the count.

App wraps the root tool adapters with tool hooks. See [Execution](execution.md#lifecycle-hooks).

## Permissions

Each tool adapter declares a `ToolKind` and extracts a `Target` (path, command, URL, or none) from its arguments. The `read` tool resolves symbolic links before extracting its target. Shell rules match the command. The OS sandbox enforces which paths the shell can write.

| kind | tools |
|---|---|
| `Read` | `read` |
| `ReadWithoutWorkspace` | `web_fetch` |
| `Edit` | `memory` (root writable workspace outside Plan), `agent_manage` when applying a closed child's worktree |
| `Shell` | `shell` with an offline sandbox, network-enabled sandbox, or (root-only, when enabled) unsandboxed host command target |
| `Agent` | `agent_spawn`, `agent_send`, `agent_manage` (`action: "apply"` evaluates `ToolKind.Edit` against the caller's writable target directory) |
| `Harness` | `task_stop`, `ask_user`, [`todo`](#todo-checklist), [`session_query`](#session-query), `skill`, `tool_search`, `group_post`, `group_read` |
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
3. `Bypass` allows the call (except `todo` and `tool_search`, which still evaluate explicit ask rules, and read-only workspace/extra-dir edit boundaries).
4. Matching ask rule prompts the user, except for `ask_user`.
5. Matching allow rule allows the call.
6. The mode default decides:

| mode | default |
|---|---|
| `Auto` (default) | Allow harness and agent calls, offline sandboxed shell, in-scope reads (including `extraDirs`), and in-scope edits/worktree application. Classify other calls (including `memory` writes under `GALATEA_HOME`). |
| `Ask` | Allow the same in-scope calls. Prompt directly for other calls. |
| `Plan` | Allow in-scope reads, offline read-only shell, and agent and harness calls. Attenuate all `extraDirs` to read-only. Prompt for other calls. |
| `Bypass` | Allow all calls that pass deny rules and the tool's own boundary. |

In-scope reads include the workspace, `extraDirs` (subject to live path availability), Session storage, workspace memory (omitted for blind reviews), and authorized read-only managed worktrees (descendant checkouts and same-Group, same-repository peer checkouts for non-`None`, non-blind-review members). Read-only `extraDirs` remain denied for `Edit` even if nested under a writable parent directory or unavailable on disk. The host checks the destination directory when applying a managed worktree. Network-enabled shell commands, unsandboxed shell commands, `memory` writes under `GALATEA_HOME`, and MCP calls are outside the automatic scope.

Plan Sessions expose a read-only tool catalog, refuse writable child delegation, and offer only one-time approval for external-tool prompts. A Session must finish or stop its current turn before switching to Plan, and mode changes refresh the cached instruction prefix. Background work already running keeps its original permissions, while background delegation re-checks the current mode before starting or messaging a writable child.

Asked calls record the reviewed working directory in `WaitingForPermission` and publish `Event.TaskChanged`. Approval requires that directory to match. The resumed turn receives the settled outcome as the original call's result.

In `Auto` mode, App resolves the configured classifier binding for each review, falling back to the Session model, and reads the latest `permissions.classifier_environment`, `classifier_allow`, and `classifier_block` guidance from the configuration snapshot. The classifier reviews the working directory, effective `extraDirs`, recent user requests, and the proposed action, including whether a command can use the network or runs unsandboxed as the host user. It reviews risks such as local data disclosure and irreversible external writes. Commands or serialized arguments above 4,096 UTF-16 code units ask the user directly. The host also asks on a block, invalid verdict, exception, or 30-second deadline. Classifier usage charges Session spend.

For "always allow" answers, `Permissions.suggest` generates a URL rule as described above, an absolute path rule (`tool(//path)`), one rule per command part, or the bare tool name. It suggests nothing for unsandboxed targets, ineligible commands or targets containing `*`.

## Delegation

`agent_spawn` creates a private child Session, queues `prompt` as its first input (`Source.Peer(PeerOrigin.Session parent)`), wakes it, and returns `{"session_id": "...", "worktree_id": ..., "base_commit": ..., "auto_close": ...}` inline (no long-running parent task). Arguments control five orthogonal aspects:

- **`context`**: `"fresh"` (default, clean context for unbiased research or blind review) or `"fork"` (atomically copies the caller's active branch prefix and referenced Session files up to the calling turn, patching unanswered tool calls as `Unknown` without copying tasks; `origin_turn_id` still records the spawning turn for `rewind`).
- **`workspace`**: `"readonly"` (default, shares caller's directory read-only), `"none"` (no directory, no file/shell tools), `"worktree"` (requires a writable caller outside `Plan` inside a Git repository and under `HostConfig.maxActiveWorktrees`; the host registers a managed Git worktree outside `GALATEA_HOME` and confines writes to that checkout while keeping the shell offline and parent `.git` admin metadata protected; newly acquired checkouts are discarded if child creation fails), or `"readonly_worktree"` paired with `worktree_id` (mounts an active or sealed worktree the caller is authorized to read via `HostConfig.canReadWorktree` as `Workspace.Worktree(_, ReadOnly)`—strictly confined to that single checkout and never sealed or reclaimed when the reviewer closes or is deleted).
- **`provider`, `model`, `reasoning_effort`, `profile`, `instructions`**: Optional heterogeneous overrides resolved through `HostConfig.resolveSpawn` (omitting `reasoning_effort` inherits profile or parent effort, while `null` clears it). Each spawned Session freezes its own resolved `profile`, `rawPrompt`, `instructions`, and model settings independently of its root.
- **`tools`**: Optional tool allowlist intersected with the parent's selected tools and the capability-filtered child catalog.
- **`auto_close`, `wait`**: `auto_close` defaults to `true` for non-owning workspaces (`none`, `readonly`, `readonly_worktree`) and `false` for writable `worktree` children (explicit booleans always override). Setting `wait: true` on `agent_spawn` or `agent_send` yields the parent turn once every call in the batch succeeds (suppressed during isolated print turns so `galatea -p` emits a visible reply).

Permissions strictly attenuate on delegation (`Plan > Ask > Auto > Bypass`), and delegation is strictly single-level: only `Root` Sessions (including `Root` members of a Group) can spawn, message, or manage private `Child` Sessions. `Child` Sessions never inherit parent `extraDirs`, can never join a Group, cannot spawn grandchildren, and never retain, receive, or execute `memory`, `agent_spawn`, `agent_send`, `agent_manage`, MCP tools, `tool_search`, network-enabled or unsandboxed `shell`, or Group tools (`group_post`, `group_read`). `Workspace.None` Sessions receive neither file tools nor `shell`.

Round 1 (`agent_spawn`) and every follow-up round (`agent_send`) are symmetric. Whenever an open private child finishes a turn (natural reply, incomplete turn, or error/interrupt notice):

- When `auto_close` is `false` (or the child still has queued inputs, unfinished tasks, or undelivered background task notifications), `Store.DeliverChildReport` atomically advances `sessions.parent_reported_id` and queues `Input(Peer(Session child), …)` on the parent's active branch before starting any overlapping queued follow-up, keeping an owned `Worktree(_, ReadWrite)` `Active` across follow-up rounds.
- When `auto_close` is `true` and the child has no queued inputs, unfinished tasks, or undelivered background notifications, the host closes the child and finishes sealing or auto-reclaiming any owned worktree first, and only then delivers `Input(Peer(Session child), …)` and wakes the parent—so neither sibling wakes nor the parent itself can observe the report while the worktree is still busy sealing.

`agent_send` queues a follow-up message on an open direct child Session and wakes it (optionally passing `wait: true`). `agent_manage` controls direct child Sessions with `action`: `"stop"` (interrupts active work while keeping the child open and its worktree `Active`), `"bind_model"` (rebinds an idle open child's provider/model/effort), `"close"` (closes the child, seals or auto-reclaims its owned worktree, and returns `{"session_id": "...", "closed": true, "worktree_id": ..., "worktree_state": ..., "diff_summary": ...}`; retrying `"close"` on an already-closed direct child retries sealing if a previous seal failed), or `"apply"` (with optional `reclaim: bool`, gated through `ToolKind.Edit` permissions against the caller's writable `Workspace.Dir`, applying a closed direct child's `Sealed` worktree cleanly as unstaged edits). `task_stop` stops any task in the calling Session or its direct children. Child spend also charges the root Session in the same SQLite transaction so one budget covers the root and its children.

## Session query

`session_query` accepts `{"sql":"SELECT ..."}` and runs one read-only SQLite statement against the allowed [store tables](#store): `sessions`, `messages`, `messages_fts`, `tasks` (including structured `facts`), and `worktrees`. Raw Group tables (`groups`, `group_members`, `group_messages`, `group_wakes`, `group_positions`) are excluded from the SQLite authorizer allowlist so Group transcripts require open membership through `group_read`. Bindings `$session_id` and `$workdir` hold the calling Session's ID and working directory (or `NULL` for `Workspace.None`). The tool is allowed by default in every mode and honors explicit ask and deny rules.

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

`todo` is a `Harness` built-in available to root and child Sessions in all modes including `Plan`, honoring explicit `ask` and `deny` rules (even in `Bypass`). It executes inline in-process without consuming leaf task slots, commits `Part.TodoList`, updates `messages.last_todo_id` on the branch so rewind, fork, and restart stay branch-consistent, and never alters the frozen instruction prefix.

## Questions

`ask_user` accepts a `question` (up to 8,000 characters) and up to 6 `options` (up to 60 characters each); users can always answer freely. A matching deny rule blocks the call, and ask rules are otherwise bypassed so the question opens directly.

The task enters `WaitingForAnswer`, and the Session parks once the other calls finish their normal batches. `Host.Respond` settles the call as `Returned "The user answered: …"`. The next request receives the answer as the original tool result. Crash recovery cancels open questions.

## Events

`HostConfig.publish` receives live `Event` values: `MessageAppended`, `Delta` (streamed text or visible reasoning with the model request's branch anchor), `TaskChanged`, `Retry`, `SessionFault` (a tracked worker failed, including tool outcome persistence), `SessionChanged`, `TurnFinished` (marking completion of a `SendWhenIdle` client turn by originating input receipt), `GroupUpdated`, `GroupMessage`, and `GroupDeleted`. Events report committed facts and live progress; storage remains the source of truth.

## Host configuration

| field | default | meaning |
|---|---|---|
| `model` | — | Resolves a `ModelAdapter` for a Session's settings. |
| `toolSnapshot` | `ToolSnapshot.defaults tools` | Supplies one `ToolSnapshot` (`adapters` plus optional `shell: SessionCapabilities -> ToolAdapter` factory). Core filters tools through a single pure `SessionCapabilities` function, adds built-in `agent_spawn`, `agent_send`, `agent_manage` (root-only), `task_stop`, `ask_user`, `todo`, `session_query`, and Group built-ins (`group_post` and `group_read` for open unmuted Group members), excludes Edit adapters in Plan and read-only workspaces, and excludes file/shell adapters in `Workspace.None`. |
| `retainedResult`, `retentionHeading` | none; `"Pinned tool results:"` | Identifies tool calls whose results stay pinned across compaction and names the retention section. |
| `instructions` | empty | Builds the instruction prefix for a Session from its own frozen `profile`, `rawPrompt`, and `instructions`. |
| `resolveSpawn`, `resolveBindModel` | inherit parent / keep settings | Resolves optional `provider`, `model`, `effort`, `profile`, and `instructions` overrides for child creation (`agent_spawn`) and idle child model rebinding (`agent_manage(bind_model)`). |
| `acquireWorktree`, `sealWorktree`, `applyWorktree`, `reclaimWorktree`, `discardWorktree` | unavailable / no-op | App hooks for registering/creating managed Git worktrees, capturing `WorktreeSeal` (`diffSummary` and `clean`) on close, applying a `Sealed` worktree cleanly to a same-repository target working tree, removing checkouts on auto-reclaim / `Host.ReclaimWorktree` / `Host.Delete`, and discarding unclaimed checkouts on failed creation. |
| `canReadWorktree` | owner / parent / same-Group | Returns one reader's check for read-only delegation, file and shell access, and Group roster annotations, so per-reader probes run once. `WorktreeRelation.visible` is the single visibility rule: the owner, or a reader with a workspace outside a blind review reading a child's or Group peer's worktree. The App hook also requires Group peer worktrees to share the reader's repository, and every readable worktree to lie under the managed worktree root. |
| `stop` | no-op | Accepts a completed standalone root turn or returns feedback for another step. |
| `allowUnsandboxed` | `true` | Supplies the current `permissions.allow_unsandboxed` switch at admission and launch. |
| `rules` | none | Supplies current permission rules on each decision. |
| `permissionScope` | `Ok` (no extra protected or readable paths) | Session-aware callback (`Session -> Scope -> Result<Scope, string>`). `Galatea.App` sets `worktreeRoot`, protects application data and `<workdir>/.git` hooks/pointer, and adds project memory plus authorized read-only worktrees to `readablePaths`. |
| `classifier` | none | `Auto` mode classifier (reads `Source.User` messages only); without one, `Auto` asks. |
| `clock` | UTC system clock | Time source for timestamps, retries, and metrics. |
| `home` | user home directory | Base path for `~/` permission patterns. |
| `publish` | no-op | Callback receiving live `Event` notifications (always invoked outside the host runtime lock). |
| `contextWindow`, `reservedOutput` | 200,000; 32,000 | Compaction threshold inputs. |
| `maxTasks` | 16 | Concurrent leaf tool slots per host (excess tasks queue as `Pending`). |
| `maxActiveWorktrees` | 16 | Cap on concurrent `creating` + `active` managed worktrees (enforced in both `HostWorktrees` admission and `Store.ReserveWorktree`). |
| `maxGroupAutoHops` | 24 | Cap on consecutive automatic agent-to-agent Group relays with non-empty `wake` before pausing for human input or `Continue`. |
| `deferredMcpThreshold` | 10 | Threshold above which a root Session's selected MCP schemas defer behind `tool_search`. |
| `inlineChars` | 30,000 | Inline tool result size limit (including `session_query`). |
| `retryDelays` | 1, 2, 4, 8, 16 s | Backoff schedule for unstarted transient provider errors. |
| `classifierTimeout` | 30 s | Deadline for one `Auto` classifier request. |

## Backup

`Backup.stage` copies `galatea.sqlite` (and any active journal or WAL) plus non-queued Session directories into an empty private staging directory under the exclusive store lock, runs caller-supplied validation, and writes a clean single-file snapshot via the SQLite backup API. Entry traversal opens files relative to their parent directory handles and rejects symbolic links and special files. `Backup.stage` refuses overlapping source and staging paths and fails while any host holds the store open. See [Store and backup](configuration.md#store-and-backup) for `galatea backup` and `galatea restore`.
