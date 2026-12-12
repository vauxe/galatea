# Agent core

`src/Galatea.Agent` stores conversations, builds model requests, evaluates permissions, schedules tasks, and recovers interrupted work. Its only project dependency is `Galatea.Core`. Runtime supplies model and tool adapters through `HostConfig` and exposes maintenance operations to App. See the [project graph](../ARCHITECTURE.md#responsibilities-and-dependencies).

Agent and Protocol share `TodoItem`, `TodoStatus`, `WorktreeState`, and pure validators through Core. Agent owns the SQLite representation, including the case-sensitive todo tags in stored JSON. Protocol owns the client representation. Common handles shared OS and catalog operations outside Agent.

## Core types

| type | meaning |
|---|---|
| `Session` | ID, lineage (`Root` with optional selector, or single-level `Child` with its `Root` parent and initiating `origin` turn ID), title, `head` message ID, `Settings`, recorded spend, optional budget, `closed` flag, and `createdAt`. |
| `Settings` | Optional `providerProfile` name, optional `profile` name, `rawPrompt` flag, model, reasoning effort, `Workspace`, `extraDirs` (up to 16 additional `ReadOnly` or `ReadWrite` directories for root Sessions), selected tool names, optional Session instructions, `PermissionMode`, and `EscalationPolicy`. |
| `Workspace` | `None` (no directory, no file/shell tools), `Dir` (`path` and `ReadOnly` or `ReadWrite`), or `Worktree` (host-managed `WorktreeRef` with `id`, `repoRoot`, `path`, `baseCommit`, and `WorkspaceAccess`: `ReadWrite` for the exclusive owner or `ReadOnly` for a borrowed blind-review mount). |
| `Message` | ID, Session ID, parent message ID, timestamp, and `MessageBody`. |
| `MessageBody` | `Input` (source and parts), `Assistant` (one model turn), `Result` (reply to one tool call), `Summary` (compaction boundary), or `Notice` (harness notice). |
| `Source` | Flat four-way provenance: `User` (direct human input, the sole trusted input for the `Auto` classifier), `Peer` (`Session` or `Group` collaboration input), `Task` (background task settlement), or `System` (named host/hook input). The model sees the source. |
| `Part` | `Text`, `Image` (a Session file), `Saved` (a Session file with an inline preview), `Diff`, or `TodoList` (the Session's current checklist). |
| `TaskRecord` | One finite tool invocation: call details, `TaskState`, optional structured `TaskFacts`, output file path, and timestamps. |
| `TaskFacts` | Host-recorded execution facts stored atomically with the task outcome: `Shell` (`exitCode`, `timedOut`). Child Sessions and managed worktrees are tracked authoritatively in `sessions` and `worktrees`. |
| `TaskState` | `Active` (`Pending`, `Approved`, `WaitingForPermission` with reviewed working directory, `WaitingForAnswer`, or `Running`), or `Done` with an `Outcome`. |
| `Outcome` | `Returned` parts, `Failed`, `Denied`, `Cancelled` (never started or stopped before start), or `Unknown` (started, result not observed). |
| `TaskReply` | `Finished` outcome, or `Started` with task ID and output file when a task outlives its inline wait. |

Session display state is derived on demand (`Loop.sessionState`) and never stored: `Closed`, `WaitingForUser` (while any task is `WaitingForPermission` or `WaitingForAnswer`), `Running` (while a model step or task is active), or `Idle`.

## Store

`Store` opens three unpooled SQLite connections to `<data>/agent/galatea.sqlite` in WAL mode. Scheduling reads and Session observation body reads use separate read-only connections. Writes use a read/write connection. Each connection uses a 10-second busy timeout and serializes its own transactions. Reads run in deferred transactions against a committed snapshot while writes proceed. Writes use immediate transactions with `synchronous = FULL` and foreign keys enabled.

Opening the store takes a shared lock on `store.lock`. Backup and restore require an exclusive lock. Only an empty database with no user objects can be initialized at SQLite `user_version` 10. Opening an existing store checks its version (rejecting earlier and unknown future versions without modification), SQLite integrity, foreign keys and Session lineage before enabling WAL. It verifies that every child references an existing `Root` parent (`root_id = parent_id`) and every `group_members` row references an existing `Root` Session. If `galatea.sqlite` is absent while legacy `agent.sqlite` or `channels.sqlite` exists in the same store directory, opening fails rather than mixing legacy `sessions/` files with a new database.

```sql
sessions(id, parent_id, root_id, origin_turn_id, title, selector, head_id, settings, worktree_id, workspace_path, workspace_access, extra_dirs, spent, budget, closed, auto_close, created_at, parent_reported_id, needs_recovery, last_activity_at, first_user_id, activated_tools, needs_binding)
session_cleanup(id)
store_identity(singleton, id)
retired_commands(id, input_id, attempts)
messages(seq, id, session_id, parent_id, client_id, client_digest, non_interactive, origin_id, queued, kind, has_error, body, created_at, first_user_id, last_background_id, background_task_id, last_todo_id, run_state, answer_id, attempts, report_to)   -- unique non-null client_id and answer_id
messages_fts(body_text)  -- FTS5 trigram index, rowid = messages.seq
tasks(id, session_id, turn_id, call_id, name, arguments, state, done, output, facts, started_at, finished_at, opaque_write, report_reserved)
edit_claims(task_id, session_id, path)  -- unique task and path, survives Session deletion
worktree_apply(singleton, claim_id, worktree_id, target)
worktrees(id, owner_session_id, repo_root, path, base_commit, state, diff_summary, created_at, updated_at)
groups(id, title, agent_hops, archived, created_at, updated_at)
group_members(group_id, session_id, handle, position, is_coordinator, muted, delivered_seq, joined_at)  -- UNIQUE(session_id), UNIQUE(group_id, handle), UNIQUE(group_id, position), partial unique index on is_coordinator = 1
group_messages(seq, id, group_id, sender_kind, session_id, handle, content, created_at, post_id, post_digest)
group_wakes(input_id, group_id, session_id, kind, held, trigger_seq, attached_seq, created_at)
group_positions(group_id, last_position, last_speaker_position)
```

Key storage operations and invariants:

- **Session deletion**: The Host commits removal of the Session records and queues their directory IDs in the same transaction. Cleanup retries on restart and after subsequent deletions. A queued ID stays reserved until its directory is gone. Backups omit these directories.
- **Messages and queues**. `Append` advances the head. `Queue` stores an unparented input. At a boundary, `AttachQueued` links context through at most one client submission, private peer input or task report. A held client submission blocks the remaining prefix. Direct `Send`, `SendWhenIdle`, `SendContext` and `SideQuestion` refuse Group members.
- **Admission**. After checking for a duplicate receipt, the writer counts queued inputs (including held ones), active turns, Group deliveries and reserved reports. The limits are 64 per Session and 4,096 per store. Check all recipients in the same transaction. A child request needs room in the child and its parent. A detachable task needs a future private slot and, in a child, room for its next parent report. If that space is unavailable the worker stays inline. Closing a Session releases its pending capacity.
- **Task delivery**. The host serializes timeout and settlement. If the worker finishes first, the waiter receives its inline result. If the handle wins, one transaction settles the task and replaces its reservation with a queued private report. A closed or abandoned destination releases the reservation. Publishing the completion event never creates another report.
- **Idempotency**: A Session command ID is unique across the store. Check the target and intent digest before mutable admission checks, then check again in the accepting transaction. Redelivery returns the existing receipt. Conflicting reuse fails. Deleting a Session retains its command IDs in `retired_commands` to prevent resurrection. Human Group posts normalize their dispatch payload and compute one authoritative digest in `StoreGroups`.
- **Root forks** retain the selected history and copy its referenced files. Queued client runs stay with the source. A copied final assistant message carries the original input ID in `origin_id`, including through later forks. It has no client command, run or authority over the source tasks. A copied peer message never delegates a job.
- **Answer retention** uses the original run while it exists. After explicit source deletion, the tombstone records the command ID, the answered input ID and attempt count. Lookup selects the earliest surviving root copy by indexed origin and sequence. Removing the last copy makes the answer unavailable. The command ID remains retired.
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

At startup the host settles [ordinary runs](#loop) first. Task recovery then queries the partial index on `needs_recovery` to inspect only flagged Sessions. Transactions set `needs_recovery` whenever they create an unfinished task, append a turn with tool calls or a background handle, or rewind onto a branch that may expose unfinished work.

For each flagged Session, recovery loads its active branch, queued notifications, and tasks, then applies these rules atomically:

- `Running` tasks become `Unknown` (except uncommitted `todo` calls, which settle as `Cancelled`).
- `Pending`, `Approved` (queued after approval), `WaitingForPermission`, and `WaitingForAnswer` tasks become `Cancelled`.
- Unanswered tool calls on the latest assistant turn receive results from their recorded tasks, or a `Cancelled` result if no task was recorded.
- Any task previously answered with a handle emits a completion notification if the active branch lacks one (preserving notifications already queued).

Recovery clears `needs_recovery` in the same transaction as its repairs. After task and Group recovery, `RecoverPrivateChildren` delivers an unreported saved answer before settling subsequent queued requests individually. Each interrupted child request gets a terminal notice and a private interruption report for its open on-branch parent. Delivery releases the reservation and advances `parent_reported_id` atomically. Repeated restarts issue no model calls for those requests. A completed auto-close child with no further work closes on recovery. An interrupted child stays open.

An `apply_patch` grant moves the task from `Pending` or `Approved` to `Running` and records its path in `edit_claims` in the same transaction. A stop that wins this race prevents execution. After the grant, cancellation is a request and the worker may already have published the file. A definite result releases the path in its settlement transaction. An `Unknown` result keeps the claim, holds queued client runs and suspends further model steps in the affected Session.

Across the store, the host refuses grants for the same path, ancestors and descendants of an outstanding edit. A write-capable adapter without a known edit path, including shell, conflicts with every patch. Whichever starts first blocks the other's grant until settlement. An unresolved edit keeps its claim even when the Session is deleted. At most 64 claims can be outstanding. [Offline reconciliation](configuration.md#reconcile-an-interrupted-edit) releases only the inspected claim and preserves the recorded outcome.

## Context

`Context.build` assembles a `ModelRequest` from the instruction prefix, offered tool specs (sorted by ordinal name), and the active path from `head` back to the latest `Summary`.

The host freezes the rendered instruction prefix on a Session's first request and reuses it for context estimates. Working-directory, `extraDirs`, or standing tool selection changes, full compaction, rewind, and Session close invalidate the snapshot. Transient schema changes—dynamic `task_stop` availability and deferred MCP activations via `tool_search`—preserve the frozen instruction prefix while recalculating `/context` estimates and clearing reported-input token anchors whenever the offered `ModelRequest.tools` list changes. A turn-scoped `non_interactive` turn preserves the interactive frozen snapshot by rendering and caching a separate turn-local snapshot and unconditionally clears reported-input token anchors on entry and exit. Session instructions are stored in SQLite independently of the message path. Microcompaction and `memory` tool writes preserve the frozen prefix. Full compaction and host recovery rebuild it using the same stored text and latest project memory. Once 256 snapshots are cached, inserting another evicts snapshots for Sessions without an active step.

### Context breakdown

`Host.ContextBreakdown` inspects the active path with the same estimator used for compaction, accounting for the rendered instruction prefix and offered tool schemas. The usable window equals the model's context window minus reserved output (capped by known `maxInput`), floored at zero.

When no microcompaction cutoff is pinned, the latest positive provider input count from a full, unpinned normal turn committed by this host can anchor the total estimate while that turn remains on the active path. The estimator adds the replayed assistant turn and any later messages. A host restart, binding or tool-catalog refresh, offered tool-schema change (such as dynamic `task_stop` appearing/disappearing or `tool_search` activating an MCP tool), `non_interactive` turn entry/exit, summary, rewind, or pinned cutoff clears that anchor so older full results are estimated structurally until a new unpinned turn establishes a fresh anchor. Category totals always approximate the active request, so rounding and anchoring can make their sum differ slightly from the overall estimate.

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
2. **Attach**: The host first checks for a suspended tool turn. An active client or private run keeps its place through tool results and follow-up steps. The next client input attaches only after release. If the head does not need a model reply, the Session goes idle.
3. **Budget check**: If the Session's or its root's spend has reached its budget, the host appends `Notice "The Session budget is spent."` and stops. Within a budgeted root subtree, charged provider operations (normal turns, compaction summaries, side questions, and permission classifier calls) serialize across Sessions sharing that root, and `agent_spawn`/`agent_send` fail fast once the budget is spent, so at most one admitted charged operation can overshoot. Unbudgeted roots remain concurrent.
4. **Model step**: The host compacts if needed, streams the assistant turn, and publishes deltas.
5. **Retry**: Unstarted errors marked retryable by the adapter (rate limits and outages by default) retry after jittered delays based on 1, 2, 4, 8, and 16 seconds (`0.75x`–`1.25x`, honoring the full `retryAfter` within the 60-second wait budget), publishing `Event.Retry`. A longer server cooldown stops automatic retries and the error includes the requested wait. Other errors append a notice and stop.
6. **Commit turn**: Before persisting the assistant turn, the host classifies it as a call-free `Natural` completion, a `ToolUse` batch with calls, or an incomplete turn (including `OutputLimit`, `ContextLimit`, `Other`, `ToolUse` without calls, or `Natural` with calls). When a turn carries a `responseSchema` (`--json-schema`), live deltas are suppressed and a call-free `Natural` reply is validated against the local zero-reflection JSON Schema validator before commit; on mismatch and within budget, the host retries correction at most once via `Source.System "json-schema"` before failing the turn without committing invalid output. Incomplete turns retain generated text, visible reasoning, and usage, drop `calls` and opaque `native` replay data (rewriting a contradictory `Natural` stop to `Other`), append an error notice, and stop without executing tools or invoking `Stop` hooks (when `responseSchema` is set, an incomplete turn charges usage and appends its error notice without persisting partial non-JSON text as an assistant message). Token usage always charges the Session (and its root for child Sessions).
7. **Permissions and task slots**: Each tool call evaluates permissions against the settings active when streaming finished and records its task. File, `web_fetch`, shell, Skill, and MCP adapters share `maxTasks` host slots. A bounded FIFO holds eligible calls until a slot opens. Across all Sessions, at most `4 × maxTasks` leaf calls may be queued, executing or settling, with a combined argument budget of 64 MiB measured as two bytes per UTF-16 code unit. Calls beyond either limit receive a terminal `Denied` reply without a worker or background handle. Waiting for human approval consumes no slot. Workers release execution slots after settlement. Built-in coordination (`agent_spawn`, `agent_send`, `agent_manage`, `task_stop`, `ask_user`, `group_post`, `group_read`), checklist (`todo`, executed inline in-process), and `session_query` tools bypass leaf slots so waiting parents cannot deadlock their children. The host admits `group_post`, `agent_manage` and `agent_send` in order and defers later ordered mutations across open permission prompts. Group posts take effect at batch settlement.
8. **Batch execution**: Consecutive concurrency-safe `ToolEffect.ReadOnly` (including `read`, `skill`, read-only MCP mounts, and concurrency-safe built-ins such as `agent_spawn`, `task_stop`, `ask_user`, `todo`, `session_query`, `tool_search`, and `group_read`) and `ToolEffect.ControlledNetwork` (`web_fetch`) calls run in a parallel batch; `ToolEffect.IsolatedWrite` (`apply_patch`, `memory`), every `shell` call (regardless of its effective per-call permission classification), `ToolEffect.HostOrExternal` (default MCP mounts), and ordered coordination mutations (`agent_send`, `agent_manage`, `group_post`) each get their own sequential batch. Earlier batches wait for inline adapters to finish before the next batch starts, while zero-wait adapters such as `shell` with `background: true` return handles immediately when [report capacity](#store) is available. Within a parallel batch, the host admits up to `max(1, maxTasks)` leaf calls at a time and admits the next leaf as soon as one returns an inline reply or background handle. Built-in calls in the same batch bypass this limit. Each adapter in the final batch measures its own inline wait from the start of that batch, including time spent waiting for admission. The host commits one `Result` per call in the assistant's original order. An interrupt records `Cancelled` for skipped calls. A pending approval or unsuccessful `apply_patch` blocks later calls in the same proposal. They receive `Denied` results so the model can propose them again after seeing the edit outcome.
9. **Continue or stop**: A complete tool turn starts another step. A root turn without calls ends the loop once its `Stop` hook passes or reaches its revision limit.

If a call needs user input, the other admissible calls complete their normal batches first. The turn parks with the prompts open. An approved call enters `Approved` and executes after those batches. Approved calls run one at a time and count as active work even while another prompt is waiting for the user. Once all waits settle, the host commits the results together before attaching queued input or making another model request. If tool admission fails after the assistant turn commits, the host cancels uncommitted prompts and pairs every issued call before recording the error notice.

When the tool catalog swaps, the host lets steps, suspended permission turns, and background tasks drain on any adapters they already hold. The drain follows adapters that move from a step to a suspended turn or background task during the swap. Retired mounts close after the last holder finishes. At shutdown, the host releases suspended turns after waiting for active work to stop.

An ordinary client submission owns one run on its original input row. Idle admission attaches it directly to `head`. Ordinary queued admission waits for activation in arrival order. Each primary provider attempt increments `attempts` before handoff. After validation and the stop hook accept a natural answer, the host commits `answered` and its assistant record ID together. An earlier assistant message, delta or tool step alone cannot complete a run. Failure, interruption and cancellation leave no answer reference. Completion events prompt a fresh read of this state. Rewind and compaction preserve the original records.

At startup the store marks active client runs interrupted and queued client runs held. Terminal states are unchanged. Explicit resume releases the oldest held input of an open Session. Until all held inputs are resumed or cancelled, new client submissions are refused with the next input ID. Existing receipts remain available. A targeted cancellation can cancel a queued or held input without disturbing another active turn.

Group wake turns run directly inside `Host`:

- **Activation and publication**. The host alternates eligible Group deliveries with private work. Each dispatch owns one receipt per addressed membership. Claim the oldest receipt by insertion order and attach up to 64 messages and 64 KiB ending at the triggering post. Mark omitted history for `group_read`. Advance `delivered_seq` through that trigger only. At settlement, the writer checks the attached receipt, current membership and recipient capacity for each explicit post in call order. The post, dispatches, task outcomes and tool replies commit together. An interrupted batch discards unpublished posts. Subscribers and recipients see the changes only after commit. Private work cannot publish or settle a Group turn.
- **Holds**. A failed workspace probe holds that delivery and blocks later dispatches to the same member. A backup restore holds the first pending delivery of each member until that member is rebound and explicitly continued. `Continue` releases the oldest hold in the Group before scheduling any new turn. Notes schedule no work, clear no holds and preserve the automatic relay count. Only addressed human posts and `Continue` reset the allowance.
- **Terminal yield and settlement**. Only the last ordered call can request `group_post(wait = true)`. A successful request or private delegation yield settles its Group wake in the tool-result transaction. A natural Group turn (`StopReason.Natural`) commits its Assistant message and wake settlement in one transaction. If no `group_post` succeeded, it publishes any non-empty final text to `group_messages` with an idempotent turn-derived `post_id` in that transaction. Failed `group_post` calls never suppress final auto-posting. Failures, interrupts, mutes, removals, archives, rewinds, or closes cancel affected wakes.
- **Startup recovery**: Attached `group_wakes` rows (`attached_seq IS NOT NULL`) settle as interrupted (emitting an idempotent recovery notice keyed by `input_id`) without replaying side effects, while eligible unstarted rows resume on ordinary host startup. Group turns skip `Stop` hooks. Group members are always `Root` Sessions (`parent_id IS NULL`), and `Host.EditPreparedGroup` invalidates cached instructions and `/context` anchors only for members whose Group-tool eligibility changes (preserving caches across Coordinator-only edits and for unaffected peers).

Tool text results exceeding the inline limit (30,000 UTF-16 code units by default) are saved to a Session file. The preview ends at a Unicode character boundary at or below the smaller of 2,000 code units and the inline limit. Each attachment save reserves a distinct name within the invocation, and each task serializes appends to its own output file. When a background task finishes, the host queues `Input(Task id, …)` with the task ID and outcome (the output path was already given in `TaskReply.Started`) and wakes the Session.

### Controls and deletion

- **Interrupt**: Cancels the active step or open prompts and approved calls in the suspended turn. The host registers step cancellation before enqueueing the worker, appends `Notice "Interrupted."` after pairing any issued calls, and leaves queued input for a later wake. Supplying an optional receipt `MessageId` scopes cancellation to that matching isolated turn (returning a no-op if it already ended or does not match) while still handing off deferred queued input unless a session-wide interrupt also occurred. Background tasks continue.
- **Close**: Marks the Session and all descendants closed, transitions any owned managed `Worktree` to `Sealed` in the same SQLite transaction so writes stop immediately across restarts, cancels steps and tasks, and seals owned worktrees once writers exit. If `sealWorktree` reports a completely clean zero-change checkout (no modified, untracked, or ignored files and `HEAD` at `baseCommit`) with a closed owner and zero open borrowers (including overlapping open `Workspace.Dir` Sessions), the host automatically transitions the worktree through `ReclaimPending` to `Reclaimed` and removes the physical checkout while retaining the SQLite audit row; otherwise the worktree remains `Sealed` with its `diffSummary`. The host publishes settled tasks, any paired results needed to complete the stored turn, and `SessionChanged` once sealing finishes. A running effect whose outcome is unknown records the Session closure as its reason. Closed Sessions refuse input, including context-only input, and drop late wakes.
- **Rewind**: Moves `head` back, holds queued client runs until explicit resume or cancellation, detaches other queued material, cancels unfinished tasks from abandoned turns, closes open children spawned or woken by those turns (sealing or auto-reclaiming those abandoned closed children's owned worktrees while keeping an open rewound Session's own worktree `Active`), and suppresses pending reports (`parent_reported_id = head_id`) for every abandoned child including already-closed auto-closing children still sealing. Later messages remain in the log. Rewinding an open private child updates `parent_reported_id` to match the rewound terminal or empty head. Before starting any task, the host checks that its issuing turn is still on the active branch.
- **Apply worktree**: `Host.ApplyWorktree` applies a `Sealed` managed worktree's non-ignored changes (including commits beyond `baseCommit`, force-staged files, and untracked files, refusing submodule gitlinks, dirty targets, managed worktree targets, and conflicts) as unstaged edits into a clean checkout at the same base commit. SQLite reserves one apply per store before Git work. Active file claims or write-capable adapters block the reservation. The claim excludes new writes and source reclamation until settlement or [manual reconciliation](configuration.md#reconcile-an-interrupted-checkout-apply). Git rechecks the target commit after patch validation. With `reclaim = true`, the host verifies owner closure and zero open borrowers up front before touching the target and reclaims the checkout to `Reclaimed` afterward.
- **Reclaim worktree**: `Host.ReclaimWorktree` reclaims one `Sealed`, `ReclaimPending`, or ownerless managed worktree checkout without deleting its owning Session or conversation history, serialized per worktree in `HostWorktrees` alongside sealing, applying, and deletion. It refuses active owned worktrees, open owners, and worktrees with open borrowers (including overlapping open `Workspace.Dir` Sessions), supports an optional locked pre-removal verification guard (rolling `ReclaimPending` back to `Sealed` on rejection), transitions successful removals to `Reclaimed` while keeping `diffSummary`, and stays tracked in `Busy()` and `WhenIdle` through `SessionChanged` publication.
- **Metrics**: `Host.RuntimeMetrics()` reports host start time, running and pending leaf counts, and slot capacity. `Host.SessionMetrics(id)` reports steps since last idle and consecutive failed/unknown tool outcomes (reset on tool success, close, rewind, or delete).
- **Delete**: `Host.Delete` checks the target and its children. Deleting an open Session, active step, or unfinished task requires `force`, which closes and cancels the subtree and waits up to 5 seconds for work to stop. The host reclaims owned worktrees before deleting Session records, skipping worktrees already in `Reclaimed` and refusing if an open Session outside the subtree borrows a worktree. A failed worktree removal leaves the closed Session and pending worktree reclamation available for retry. Once Session record removal and directory cleanup intent commit together, the host clears the live state and attempts the directory cleanup. Failed directory cleanup follows the retry rules in [Store](#store).

### Lifecycle hooks

`Stop` runs after an eligible standalone root turn with no tool calls (Runtime skips it in `Plan` mode). A block adds `hook:stop` harness input and requests another turn, up to three consecutive blocks. New user input, a tool call, or an interrupt resets the count.

Runtime wraps the root tool adapters with tool hooks. See [Execution](execution.md#lifecycle-hooks).

## Permissions

Each tool adapter declares a four-level `ToolEffect` (defined in `Galatea.Core`) and extracts a `Target` (`Path`, `Scope of CommandScope`, `Url`, or `Nothing`) from its arguments. `read` and `apply_patch` resolve symbolic links before extracting their path target, and `shell` emits a `CommandScope` (`offline`, or—for root Sessions outside `Plan` with a writable ordinary directory `Workspace.Dir(_, ReadWrite)`—`network`, or `unsandboxed` when `permissions.allow_unsandboxed` is `true`) whose effective per-call `ToolEffect` for permission review maps to `ReadOnly` (offline in `Plan`), `IsolatedWrite` (offline outside `Plan`), `ControlledNetwork` (`network`), or `HostOrExternal` (`unsandboxed`). The OS sandbox enforces which paths the shell can read or write.

| `ToolEffect` | tools |
|---|---|
| `ReadOnly` | `read`, `skill`, user-marked `read_only: true` MCP mounts, offline `shell` in `Plan`, and built-ins (`agent_spawn`, `agent_send`, `agent_manage` except `apply`, `task_stop`, `ask_user`, [`todo`](#todo-checklist), [`session_query`](#session-query), `tool_search`, `group_post`, `group_read`) |
| `IsolatedWrite` | `apply_patch`, `memory` (root writable workspace outside `Plan`), offline `shell` outside `Plan`, and `agent_manage(action: "apply")` against the caller's writable target directory |
| `ControlledNetwork` | `web_fetch` and `shell` with `network: true` (root `Dir(_, ReadWrite)` outside `Plan`) |
| `HostOrExternal` | `shell` with `unsandboxed: true` (root `Dir(_, ReadWrite)` outside `Plan` when enabled) and default (`read_only: false`) MCP mounts |

### Rules and matching

Rules live only in user and host configuration—never in project files—and take the form `Tool` or `Tool(pattern)`:

- **Path patterns** (`read`, `apply_patch`, `memory`, `agent_manage`): `*` matches within one path segment and `**` crosses segments. `//` anchors an absolute path, `~/` anchors the home directory, and other patterns resolve relative to the working directory. On macOS, restrictive (`deny`/`ask`) path matching also checks case-insensitively.
- **URL patterns** (`web_fetch`): Match `host[:port][/path*]` with an optional `http://` or `https://` prefix (matching the scheme's standard port when omitted; `*.example.com` matches subdomains). Matching canonicalizes IDN hosts and IP literals and collapses repeated slashes in paths. Always-allow suggests `web_fetch(<scheme>://<host[:port]>)`, while `Auto` reviews the full URL including path and query.
- **MCP tool rules**: Match exact tool names or `mcp__*` globs (for example `mcp__docs__*`).
- **Shell scope rules**: `shell` patterns accept only `shell(offline)`, `shell(network)`, and `shell(unsandboxed)`, and are valid only in `deny` and `ask` lists (bare `shell` in `allow` matches only offline sandboxed commands; `config.json` rejects patterned `shell(...)` entries in `permissions.allow`). There is no Bash command-prefix parser: offline sandboxed commands are kernel-confined and auto-allowed by default, while semantic guidance for `network` and `unsandboxed` escalations lives in `permissions.classifier_allow` and `permissions.classifier_block`.

### Decision order and modes

Authority is factored into two orthogonal `Galatea.Core` values: **`PermissionMode`** (`Plan`, `Default`, `Bypass`) defines the permitted capability boundary, and **`EscalationPolicy`** (`Auto`, `Ask`, `Deny`) defines how out-of-scope calls and `ask` rules resolve.

When a turn arrives with `non_interactive = true` (used by `galatea -p` and persisted on `messages.non_interactive`), the turn suppresses interactive prompts without mutating the Session's persisted `EscalationPolicy`: the Session's actual `EscalationPolicy` (including `Auto` classification and `Verdict.Allow`) still runs, while `ask_user` is omitted from offered schemas and denied and any final `Decision.Ask` (including `Auto` block, error, or timeout fallback) converts to a denial without suspending. `non_interactive` propagates to child turns spawned or woken from that turn. (An explicit `--escalation` override on `-c`/`-r` updates the stored Session binding as usual.)

`Permissions.decide` checks in order:

1. Matching `deny` rule denies the call in every mode.
2. In `Plan`, `shell(network)`, `shell(unsandboxed)`, and `IsolatedWrite` calls are denied; `HostOrExternal` calls escalate (`Ask` under `Auto`/`Ask`, denied under `Deny`).
3. Any `IsolatedWrite` targeting a `ReadOnly` `extraDir` is denied (even under `Bypass` or if nested under a writable parent).
4. `ask_user` is denied under `EscalationPolicy.Deny` (and omitted from offered tool schemas).
5. `Bypass` allows the call (except `todo` and `tool_search`, which still honor explicit `ask` rules).
6. Any `ReadOnly` path read targeting `scope.deniedPaths` (the credential denylist and `<sibling>-tmp`, excluding the Session's own directory and workspace memory) requires explicit root escalation (`Ask` under `Auto`/`Ask`, denied under `Deny`; child Sessions are denied unconditionally by `HostTools`).
7. Matching `ask` rule (except `ask_user`) escalates (`Ask` under `Auto`/`Ask`, denied under `Deny`).
8. Matching `allow` rule allows the call.
9. Automatic in-scope defaults allow: `ReadOnly` calls with `Target.Nothing`, `ReadOnly` path reads inside `readable` paths, `IsolatedWrite` path writes inside `editable` paths (workspace or `ReadWrite` `extraDirs`, excluding `protectedPaths` such as `.git/hooks`, `.git/config`, and credential paths), and offline sandboxed `shell`.
10. Everything else in `Plan` or `Default` routes to `EscalationPolicy`:

| `PermissionMode` | permitted scope |
|---|---|
| `Default` (default) | Allows in-scope `ReadOnly` reads, in-scope `IsolatedWrite` edits (`apply_patch`, worktree apply), and offline sandboxed `shell`. Unmatched out-of-scope calls (`shell(network)`, `shell(unsandboxed)`, `web_fetch`, `memory` writes under `<GALATEA_HOME>`, out-of-scope or protected root writes, and non-read-only MCP tools) route through rules and `EscalationPolicy`. |
| `Plan` | Read-only exploration: removes `apply_patch` and `memory`, restricts `shell` to offline read-only, attenuates all `extraDirs` to read-only, refuses writable child delegation, and escalates `HostOrExternal` calls for one-time approval (or denies under `Deny`). |
| `Bypass` | Allows all calls that pass static `deny` rules, read-only `extraDirs`, explicit `ask` rules on `todo`/`tool_search`, `ask_user` under `Deny`, and tool boundaries (use only in isolated containers/environments). |

| `EscalationPolicy` | out-of-scope / `ask` resolution |
|---|---|
| `Auto` (default) | Evaluates undecided out-of-scope calls with the model classifier (using `Source.User` plus `permissions.classifier_environment`, `classifier_allow`, and `classifier_block`), falling back to a user prompt on block, error, or timeout (or denial on `non_interactive` turns). Explicit `ask` rules and protected credential reads prompt the user directly. |
| `Ask` | Prompts the user directly without invoking the classifier. |
| `Deny` | Denies unmatched out-of-scope calls, `ask` rules, protected reads, and `ask_user` immediately without suspending (explicit `allow` rules still apply before escalation where ordered above). |

In-scope `readable` paths include the workspace, `extraDirs` (subject to live path availability), Session storage, workspace memory (omitted for blind reviews), authorized read-only managed worktrees (descendant checkouts and same-Group, same-repository peer checkouts for non-`None`, non-blind-review members), and non-secret system and package-source paths from `PathPolicy.readablePaths` (`/usr`, `/opt`, `~/.nuget/packages`, `~/.cargo/registry/src`, `~/.rustup`, `~/.dotnet`, minus the credential denylist and `<worktreeRoot>`, omitted for blind reviews).

A Session must finish or stop its current stepping or suspended turn before switching into `Plan` or into `EscalationPolicy.Deny`; mode and escalation changes refresh affected caches. Background work already running keeps its original permissions, while delegation re-checks the current mode before starting or messaging a writable child.

Asked calls record the reviewed working directory in `WaitingForPermission` and publish `Event.TaskChanged`. Approval requires that directory to match. The resumed turn receives the settled outcome as the original call's result.

In `Auto` escalation, Runtime resolves the configured classifier binding for each review, falling back to the Session model, and reads the latest `permissions.classifier_environment`, `classifier_allow`, and `classifier_block` guidance from the configuration snapshot. The classifier reviews the working directory, effective `extraDirs`, recent `Source.User` requests, and the proposed action, including whether a command can use the network or runs unsandboxed as the host user. Commands or serialized arguments above 4,096 UTF-16 code units ask the user directly. The host also asks on a block, invalid verdict, exception, or 30-second deadline (or denies on a `non_interactive` turn). Classifier usage charges Session spend.

For "always allow" answers, `Permissions.suggest` generates a URL rule (`web_fetch(<scheme>://<host[:port]>)`), an absolute path rule (`tool(//path)`), or the bare tool name for `Target.Nothing`. It returns `None` for all `Target.Scope` (`shell`) calls and for path targets containing `*`, so `shell(network)` and `shell(unsandboxed)` approvals are always one-time.

## Delegation

`agent_spawn` creates a private child Session, queues `prompt` as its first input (`Source.Peer(PeerOrigin.Session parent)`), wakes it, and returns `{"input_id": "...", "session_id": "...", "worktree_id": ..., "base_commit": ..., "auto_close": ...}` inline (no long-running parent task). Arguments control five orthogonal aspects:

- **`context`**: `"fresh"` (default, clean context for unbiased research or blind review) or `"fork"` (atomically copies the caller's active branch prefix and referenced Session files up to the calling turn, patching unanswered tool calls as `Unknown` without copying tasks; `origin_turn_id` still records the spawning turn for `rewind`).
- **`workspace`**: `"readonly"` (default, shares caller's directory read-only), `"none"` (no directory, no file/shell tools), `"worktree"` (requires a writable caller outside `Plan` inside a Git repository and under `HostConfig.worktrees.maxActive`; the host registers a managed Git worktree outside `GALATEA_HOME` and confines writes to that checkout while keeping the shell offline and parent `.git` admin metadata protected; newly acquired checkouts are discarded if child creation fails), or `"readonly_worktree"` paired with `worktree_id` (mounts an active or sealed worktree the caller is authorized to read via `HostConfig.worktrees.canRead` as `Workspace.Worktree(_, ReadOnly)`—strictly confined to that single checkout and never sealed or reclaimed when the reviewer closes or is deleted).
- **`provider`, `model`, `reasoning_effort`, `profile`, `instructions`**: Optional heterogeneous overrides resolved through `HostConfig.resolveSpawn` (omitting `reasoning_effort` inherits profile or parent effort, while `null` clears it). Each spawned Session freezes its own resolved `profile`, `rawPrompt`, `instructions`, and model settings independently of its root.
- **`tools`**: Optional tool allowlist intersected with the parent's selected tools and the capability-filtered child catalog.
- **`auto_close`, `wait`**: `auto_close` defaults to `true` for non-owning workspaces (`none`, `readonly`, `readonly_worktree`) and `false` for writable `worktree` children (explicit booleans always override). Setting `wait: true` on `agent_spawn` or `agent_send` yields the parent turn once every call in the batch succeeds (suppressed during isolated print turns so `galatea -p` emits a visible reply).

Permissions attenuate monotonically on delegation across both axes (`PermissionMode`: `Plan > Default > Bypass`; `EscalationPolicy`: `Deny > Ask > Auto`): `agent_spawn` restricts child permissions to be no broader than the parent's (equal authority is permitted), `agent_send` refuses messaging an open child whose permissions are broader than the parent's current authority, and turn-scoped `non_interactive` propagates through both `agent_spawn` and `agent_send`. Delegation is strictly single-level: only `Root` Sessions (including `Root` members of a Group) can spawn, message, or manage private `Child` Sessions. `Child` Sessions never inherit parent `extraDirs`, can never join a Group, cannot spawn grandchildren, and never retain, receive, or execute `memory`, `agent_spawn`, `agent_send`, `agent_manage`, MCP tools, `tool_search`, network-enabled or unsandboxed `shell`, or Group tools (`group_post`, `group_read`). `Workspace.None` Sessions receive neither file tools nor `shell`.

Round 1 (`agent_spawn`) and every follow-up round (`agent_send`) are symmetric. Whenever an open private child finishes a turn (natural reply, incomplete turn, or error/interrupt notice):

- When `auto_close` is `false` (or the child still has queued inputs, unfinished tasks, or undelivered background task notifications), `Store.DeliverChildReport` atomically advances `sessions.parent_reported_id` and queues `Input(Peer(Session child), …)` on the parent's active branch before starting any overlapping queued follow-up, keeping an owned `Worktree(_, ReadWrite)` `Active` across follow-up rounds.
- When `auto_close` is `true` and the child has no queued inputs, unfinished tasks, or undelivered background notifications, the host closes the child and finishes sealing or auto-reclaiming any owned worktree first, and only then delivers `Input(Peer(Session child), …)` and wakes the parent—so neither sibling wakes nor the parent itself can observe the report while the worktree is still busy sealing.

Both spawn and send return `input_id`, the issuing task ID reused as the unique delegated message ID. Each input reserves its own parent report. `agent_send` queues a follow-up message on an open direct child Session and wakes it (optionally passing `wait: true`). `agent_manage` controls direct child Sessions with `action`: `"stop"` (interrupts active work while keeping the child open and its worktree `Active`), `"bind_model"` (rebinds an idle open child's provider/model/effort), `"close"` (closes the child, seals or auto-reclaims its owned worktree, and returns `{"session_id": "...", "closed": true, "worktree_id": ..., "worktree_state": ..., "diff_summary": ...}`; retrying `"close"` on an already-closed direct child retries sealing if a previous seal failed), or `"apply"` (with optional `reclaim: bool`, gated through `ToolEffect.IsolatedWrite` permissions against the caller's writable `Workspace.Dir`, applying a closed direct child's `Sealed` worktree cleanly as unstaged edits). `task_stop` is offered dynamically only while the calling Session or an open direct child has unfinished tasks (a stale call after the task has finished still routes to the built-in and settles with `Outcome.Failed`) and stops any task in the calling Session or its direct children. Child spend also charges the root Session in the same SQLite transaction so one budget covers the root and its children.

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

`todo` accepts `{"items":[{"title":"...","status":"..."}]}` to atomically replace the active Session's checklist (pass `[]` to clear it). It accepts 0 to 12 items, each with a nonblank single-line `title` up to 200 UTF-8 bytes (no control characters or Unicode line/paragraph separators) and a `status` of `pending`, `in_progress`, `done`, `failed`, or `skipped`. Unknown, duplicate, or malformed keys reject the call atomically without changing the list.

`todo` is a `ReadOnly` built-in available to root and child Sessions in all modes including `Plan`, honoring explicit `ask` and `deny` rules (even in `Bypass`). It executes inline in-process without consuming leaf task slots, commits `Part.TodoList`, updates `messages.last_todo_id` on the branch so rewind, fork, and restart stay branch-consistent, and never alters the frozen instruction prefix.

## Questions

`ask_user` accepts a `question` (up to 8,000 characters) and up to 6 `options` (up to 60 characters each); users can always answer freely. Under `EscalationPolicy.Deny` (or a `non_interactive` turn), `ask_user` is omitted from offered tool schemas and denied if invoked. A matching deny rule blocks the call, and ask rules are otherwise bypassed so the question opens directly.

The task enters `WaitingForAnswer`, and the Session parks once the other calls finish their normal batches. `Host.Respond` settles the call as `Returned "The user answered: …"`. The next request receives the answer as the original tool result. Crash recovery cancels open questions.

## Events

`HostConfig.publish` receives live `Event` values: `MessageAppended`, `Delta` (streamed text or visible reasoning with the model request's branch anchor), `TaskChanged`, `Retry`, `SessionFault` (a tracked worker failed, including tool outcome persistence), `SessionChanged`, `TurnFinished` (marking completion of a `SendWhenIdle` client turn by originating input receipt), `GroupUpdated`, `GroupMessage`, and `GroupDeleted`. Events report committed facts and live progress; storage remains the source of truth.

## Host configuration

| field | default | meaning |
|---|---|---|
| `model` | — | Resolves a `ModelAdapter` for a Session's settings. |
| `providerName` | `settings.providerProfile` | Maps Session settings to an optional provider profile display name. |
| `toolSnapshot` | `fun () -> ToolSnapshot.defaults tools` | Callback (`unit -> ToolSnapshot`) supplying `adapters` plus optional `shell: SessionCapabilities -> ToolAdapter` factory. `ToolCatalog.SelectAdapters` filters tools from a `SessionCapabilities` record, adds built-in `agent_spawn`, `agent_send`, `agent_manage` (root-only), dynamic `task_stop` (offered only when `Store.HasStoppableTasks` sees unfinished tasks on the Session or an open direct child), `ask_user` (omitted under `EscalationPolicy.Deny` / `non_interactive`), `todo`, `session_query`, and Group built-ins (`group_post` and `group_read` for open unmuted Group members), excludes non-shell `IsolatedWrite` adapters in `Plan` and read-only workspaces, and excludes workspace-requiring adapters in `Workspace.None`. |
| `onSessionEnded`, `onSessionCompacted` | `ignore` | Runtime lifecycle callbacks (`SessionId -> unit`) invoked when a Session closes/deletes (removing its private `<sibling>-tmp/<session-id>` directory) and after compaction appends a summary with no unfinished tasks on that Session (clearing `<sibling>-tmp/<session-id>/.galatea-cache`). |
| `retainedResult`, `retentionHeading` | none; `"Pinned tool results:"` | Identifies tool calls whose results stay pinned across compaction and names the retention section. |
| `instructions` | empty | Builds the instruction prefix for a Session from its own frozen `profile`, `rawPrompt`, and `instructions`. |
| `resolveSpawn`, `resolveBindModel` | inherit parent / keep settings | Resolves optional `provider`, `model`, `effort`, `profile`, and `instructions` overrides for child creation (`agent_spawn`) and idle child model rebinding (`agent_manage(bind_model)`). |
| `worktrees` | unavailable / no-op (`maxActive = 16`) | Record of Runtime worktree hooks (`acquire`, `seal`, `apply`, `reclaim`, `discard`, `canRead`, and `maxActive`): registers/creates managed Git worktrees, captures `WorktreeSeal` (`diffSummary` and `clean`) on close, applies a `Sealed` worktree cleanly to a same-repository target working tree, removes checkouts on auto-reclaim / `Host.ReclaimWorktree` / `Host.Delete`, discards unclaimed checkouts on failed creation, and checks read-only visibility (`WorktreeRelation.visible`, with Runtime also requiring same-repository Group peer worktrees and paths under `<worktreeRoot>`). |
| `stop` | no-op | Accepts a completed standalone root turn or returns feedback for another step. |
| `allowUnsandboxed` | `fun () -> true` | Supplies the current `permissions.allow_unsandboxed` switch at admission and launch. |
| `rules` | `fun () -> Permissions.empty` | Supplies current permission rules on each decision. |
| `permissionScope` | `Ok` (no extra protected or readable paths) | Session-aware async callback (`Session -> Scope -> CancellationToken -> Task<Result<Scope, string>>`). `Galatea.Runtime` sets `worktreeRoot`, `projectMemory`, `deniedPaths` (credential denylist and `<sibling>-tmp`), `protectedPaths` (`deniedPaths` plus `<root>/.git/hooks`, `<root>/.git/config`, and worktree `.git` pointer files), and `readablePaths` (non-secret system/package paths and authorized read-only worktrees). |
| `classifier` | none | `Auto` escalation classifier (reads `Source.User` messages only); without one, `Auto` asks (or denies on `non_interactive` turns). |
| `clock` | UTC system clock | Time source for timestamps, retries, and metrics. |
| `home` | user home directory | Base path for `~/` permission patterns. |
| `publish` | no-op | Callback receiving live `Event` notifications (always invoked outside the host runtime lock). |
| `contextLimits` | `200_000` window / `32_000` reserved / no `maxInput` | Callback (`Settings -> ContextLimits`) supplying compaction threshold inputs. |
| `maxTasks` | 16 | Concurrent leaf tool slots per host. See [Loop](#loop) for admission limits. |
| `maxGroupAutoHops` | 24 | Cap on consecutive automatic agent-to-agent Group relays with non-empty `wake` before pausing for human input or `Continue`. |
| `deferredMcpThreshold` | 10 | Threshold above which a root Session's selected MCP schemas defer behind `tool_search`. |
| `inlineChars` | 30,000 | Inline tool result size limit (including `session_query`). |
| `retryDelays` | 1, 2, 4, 8, 16 s | Backoff schedule for unstarted transient provider errors. |
| `classifierTimeout` | 30 s | Deadline for one `Auto` classifier request. |

## Backup

`Backup.stage` holds the source lock exclusively and refuses overlap with the private stage. Entry traversal opens files relative to their parent directory handles and rejects links and special files. Snapshot creation recovers a journal or WAL only in the stage, uses the SQLite backup API to produce a clean database, validates it and writes the [backup manifest](configuration.md#store-and-backup).

Restore copies a published archive without opening the source with SQLite. It recomputes each manifest entry from the private copy and compares the bytes in order. No manifest path is opened. After verification and store validation, one transaction rotates the store identity, interrupts active client runs, holds queued inputs and revokes the archived Session bindings. Publication renames the complete directory on the destination volume and syncs the parent.

Each restored Session loses its frozen provider, workspace, extra directories and activated tools. Permission bypass resets to default and automatic escalation resets to ask. Plan and deny restrictions survive. The durable `needs_binding` flag also follows root forks. The user must select a provider independently for each Session before model execution or new delivery. A parent agent cannot make this first selection for a restored child. Roots can receive a new workspace grant. Children remain without a workspace. Rebinding alone leaves held runs and Group deliveries in place. See [restore commands](configuration.md#store-and-backup).
