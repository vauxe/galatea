# Agent core

`src/Galatea.Agent` runs Sessions: it stores conversations, builds model requests, evaluates permissions, schedules tasks, and recovers interrupted work. It has no dependency on `Galatea.App`; App supplies model and tool adapters through `HostConfig`.

See [Architecture](../ARCHITECTURE.md) for the design rationale behind these contracts.

## Core types

| type | meaning |
|---|---|
| `Session` | ID, parent and root IDs, title, optional root `selector` (a client-facing name for a root Session), `head` message ID, `Settings`, recorded spend, optional budget, `closed` flag, and `createdAt`. |
| `Settings` | Model, reasoning effort, working directory, selected tool names, and `PermissionMode`. |
| `Message` | ID, Session ID, parent message ID, timestamp, and `MessageBody`. |
| `MessageBody` | `Input` (source and parts), `Assistant` (one model turn), `Result` (reply to one tool call), `Summary` (compaction boundary), or `Notice` (harness notice). |
| `Source` | `User`, `Agent` (child Session), `Task` (task notification), or `Harness` (named harness hook/function). The model sees the source. |
| `Part` | `Text`, `Image` (a Session file), or `Saved` (a Session file with an inline preview). |
| `TaskRecord` | One tool call or child agent: call details, `TaskState`, output file path, and timestamps. |
| `TaskState` | `Pending`, `WaitingForPermission` (with reviewed working directory), `WaitingForAnswer`, `Running`, or `Done` with an `Outcome`. |
| `Outcome` | `Returned` parts, `Failed`, `Denied`, `Cancelled` (never started or stopped before start), or `Unknown` (started, result not observed). |
| `TaskReply` | `Finished` outcome, or `Started` with task ID and output file when a task outlives its inline wait. |

Session display state is derived on demand (`Loop.sessionState`) and never stored: `Closed`, `WaitingForUser` (while any task is `WaitingForPermission` or `WaitingForAnswer`), `Running` (while a model step or task is active), or `Idle`.

## Store

`Store` opens two unpooled SQLite connections to `<data>/agent/agent.sqlite` in WAL mode: one read-only and one read/write. Both use a 10-second busy timeout and serialize their own transactions. Reads run in deferred transactions against a committed snapshot while writes proceed. Writes use immediate transactions with `synchronous = FULL` and foreign keys enabled.

Opening the store takes a shared lock on `store.lock`; backup and restore require an exclusive lock. The schema is SQLite `user_version` 4, and startup refuses incompatible stores without modifying them.

```sql
sessions(id, parent_id, root_id, title, selector, head_id, settings, spent, budget, closed, created_at, needs_recovery, last_activity_at)
messages(seq, id, session_id, parent_id, client_id, client_digest, origin_id, queued, kind, has_error, body, created_at)   -- UNIQUE(session_id, client_id)
messages_fts(body_text)  -- FTS5 trigram index, rowid = messages.seq
tasks(id, session_id, turn_id, call_id, name, arguments, state, done, output, started_at, finished_at)
```

Key storage operations and invariants:

- **Messages and queues**: `Append` links a message as the new `head`. `Queue` inserts input with `queued = 1` and no parent (used by `Host.Send` and background notifications), and `AttachQueued` links queued input under `head` at the start of each loop step.
- **Idempotency**: Client submissions carry an ID and payload digest. Redelivering the same ID and digest returns the stored message; reusing an ID with a different digest is refused.
- **Traversal**: `Path` walks from `head` back to the latest `Summary`. `ActiveBranch` continues through summaries to the root. `Log` returns every message in arrival sequence order.
- **Queries**:
  - `Observe` reads a Session, its log, and its tasks in one snapshot.
  - `ObserveSummaries` returns metadata ordered by indexed activity time (falling back to creation time for empty Sessions), including indexed unfinished tasks and a preview from the first user input on the current branch or queue. Handshakes and status queries request open Sessions only; listings can include closed Sessions.
  - `ObserveActive` reads metadata plus the active path from the latest `Summary` onward (including queued input) to compute exact context estimates.
  - `HasUnfinishedTasks`, `DirectChildren`, and `Descendants` use dedicated indexes.
- **Indexing and classification**: Each insert indexes visible body text from `Transcript.formatBody` in the same transaction. Attaching a queued message makes its index row searchable, and subtree deletion removes its index rows atomically. Message `kind` classification lets queries pick previews and summaries without decoding full transcripts.
- **Branching and linkage**: Rewind moves `head` back and updates `last_activity_at` to the new head (or creation time). Fork copies the kept path into a new Session. Child inputs record their initiating turn in `origin_id` (preserved across compaction), and tasks record their issuing assistant turn in `turn_id` plus a `done` flag.
- **Session files and deletion**: Files live under `<data>/agent/sessions/<id>/` in `tasks/<task>.out`, `results/`, and `files/`. Nothing is deleted automatically; `Store.Delete` deletes a Session subtree's database rows and directories and returns the removed IDs.

## Host startup and recovery

The host holds `supervisor.lock` from before opening `Store` until shutdown and executes all Sessions in that store, including children. See [Background host](configuration.md#background-host) for process lifetimes.

At startup, `Host` queries the partial index on `needs_recovery` to inspect only flagged Sessions. Transactions set `needs_recovery` whenever they create an unfinished task, append a turn with tool calls or a background handle, or rewind onto a branch that may expose unfinished work.

For each flagged Session, recovery loads its active branch, queued notifications, and tasks, then applies these rules atomically:

- `Running` tasks become `Unknown`. Interrupted child-agent tasks also tell the parent to inspect the child with [`session_history`](#session-history) before calling `agent_send` or spawning another child.
- `Pending`, `WaitingForPermission`, and `WaitingForAnswer` tasks become `Cancelled`.
- Unanswered tool calls on the latest assistant turn receive results from their recorded tasks, or a `Cancelled` result if no task was recorded.
- Any task previously answered with a handle emits a completion notification if the active branch lacks one (preserving notifications already queued).

Recovery clears `needs_recovery` in the same transaction as its repairs. When a Session loop later goes idle, the host clears the flag only if no unfinished tasks or missing results remain. Startup never resumes work automatically; it waits for explicit input.

## Context

`Context.build` assembles a `ModelRequest` from the instruction prefix, offered tool specs (sorted by ordinal name), and the active path from `head` back to the latest `Summary`.

The host freezes the rendered instruction prefix on a Session's first request and reuses it for context estimates. Working-directory changes, full compaction, rewind, or Session close invalidate the snapshot. Once 256 snapshots are cached, inserting another evicts snapshots for Sessions without an active step.

### Microcompaction

When estimated input plus reserved output reaches `contextWindow`, the host tries microcompaction first without calling the model:

1. Keep the last six messages untouched and locate the most recent finished tool result larger than 1,000 characters before them.
2. Pin that message ID as the cutoff. Requests replace every oversized finished result up to that cutoff with a fixed placeholder naming its message ID for [`session_history`](#session-history), keeping message IDs, parents, and call IDs unchanged.
3. Reuse the pinned cutoff on subsequent steps until the window fills again. `Summary`, rewind, or close clears the cutoff; SQLite always retains the original results.
4. Estimate microcompacted requests directly from their built contents (since prior provider usage may include cleared results).

Microcompaction avoids full compaction only if the resulting estimate plus reserved output is strictly below 80% of `contextWindow`.

### Full compaction

Full compaction requests a continuation summary with **Goal**, **Decisions and constraints**, **Progress**, and **Next steps** sections, asking the model to keep exact file paths, identifiers, commands, and key snippets. The host appends up to 10 unique recent paths from `read`, `edit`, and `write` calls plus a `session_history` hint, inserts the `Summary` before any trailing inputs, and copies those trailing inputs after it in order.

If a normal step hits `ContextLimit` before generation starts, the host compacts once and retries. If the compaction request itself hits `ContextLimit`, it retries up to twice: first by microcompacting older results if possible, otherwise by dropping the oldest half of the path (skipping any leading orphaned tool results) as long as a shorter nonempty suffix remains. A failed compaction appends a notice and stops the step. Clients can also trigger compaction explicitly via `Host.Compact`.

## Loop

Each Session runs at most one model step at a time. Pure loop decisions live in `Loop` and `HostState`; `Host` executes the effects.

1. **Wake**: New input, a task notification, a question answer (`Host.Respond`), or a permission denial wakes the Session. (Approving a permission launches its background task, whose completion wakes the Session.) Wakes arriving mid-step are recorded and handled when the step ends.
2. **Attach**: Queued input attaches under `head`. If the head does not need a model reply, the Session goes idle.
3. **Budget check**: If the Session's or its root's spend has reached its budget, the host appends `Notice "The Session budget is spent."` and stops.
4. **Model step**: The host compacts if needed, streams the assistant turn, and publishes deltas.
5. **Retry**: Unstarted `RateLimit` or `Unavailable` errors retry after 1, 2, 4, 8, and 16 seconds (honoring `retryAfter`), publishing `Event.Retry`. Other errors append a notice and stop.
6. **Commit turn**: The host appends the assistant turn and charges token usage to the Session (and to its root for child Sessions).
7. **Permissions and task slots**: Each tool call evaluates permissions against the settings active when streaming finished and records its task. Leaf adapters (file, shell, Skill, MCP) share `maxTasks` host slots, queueing excess tasks as `Pending`. Built-in coordination and history tools bypass leaf slots so waiting parents cannot deadlock their children.
8. **Batch execution**: Consecutive `Read`, `Agent`, and `Harness` calls run in a parallel batch; every other call gets its own batch. Earlier batches wait for inline adapters to finish before the next batch starts, while adapters with zero wait (`agent`, `ask_user`, or `shell` with `background: true`) return handles immediately. The final batch applies each adapter's inline wait before moving long tasks to the background. The host appends one `Result` per call in the assistant's original order; an interrupt stops waiting and records `Cancelled` for skipped calls.
9. **Continue or stop**: Any turn with tool calls starts another step. A turn without calls ends the loop once any `Stop` hook passes (or reaches its revision limit).

Tool text results exceeding 30,000 characters are saved to a Session file with a 2,000-character inline preview (`Loop.saveLarge`). When a background task finishes, the host queues `Input(Task id, …)` with the task ID and outcome (the output path was already given in `TaskReply.Started`) and wakes the Session.

### Controls and deletion

- **Interrupt**: Cancels the active model step and appends `Notice "Interrupted."`; background tasks continue.
- **StopTask / StopAll**: `StopTask` cancels one task. `StopAll` cancels the Session's active model step and every unfinished task.
- **Close**: Marks the Session and all descendants closed before cancelling their steps and tasks; closed Sessions refuse new input and drop late wakes.
- **Rewind**: Moves `head` back, detaches queued input, cancels unfinished tasks from abandoned turns, and closes children spawned or woken by those turns. Later messages remain in the log. Before starting any task, the host checks that its issuing turn is still on the active branch. Close and rewind both invoke `onSessionCleared`.
- **Metrics**: `Host.RuntimeMetrics()` reports host start time, running and pending leaf counts, and slot capacity. `Host.SessionMetrics(id)` reports steps since last idle and consecutive failed/unknown tool outcomes (reset on tool success, close, rewind, or delete).
- **Delete**: `Host.Delete` checks the target and all descendants. Deleting an open Session, active step, or unfinished task requires `force`, which closes and cancels the subtree and waits up to 5 seconds for work to stop before deleting files and rows. If work is still stopping, the subtree stays closed so the user can retry. Deletion clears live host state and calls `onSessionCleared` for every removed ID.

### Lifecycle hooks

- `SessionStart`: Runs before a Session's first model step; nonempty output becomes `hook:session_start` harness input. Checked lazily before the first step after restart against saved assistant turns and prior `SessionStart` feedback.
- `PreToolUse`: Runs before permission evaluation; a block records a `Denied` result.
- `PostToolUse`: Runs after tool execution; nonempty output appends feedback to a returned or failed result before storage.
- `Stop`: Runs after a turn with no tool calls; a block adds `hook:stop` harness input and requests another turn, up to 3 consecutive blocks (reset by new user input, a tool call, or an interrupt).

See [Execution](execution.md#lifecycle-hooks) for hook command execution and exit codes.

## Permissions

Each tool adapter declares a `ToolKind` and extracts a `Target` (path, command, or none) from its arguments. File tools resolve symbolic links before extracting targets.

| kind | tools |
|---|---|
| `Read` | `read` |
| `Edit` | `edit`, `write` |
| `Execute` | Reserved for unsandboxed command adapters (none registered by default) |
| `Sandboxed` | `shell` in the [workspace write sandbox](execution.md#workspace-write-sandbox) |
| `Agent` | `agent`, `agent_send` |
| `Harness` | `task_stop`, `ask_user`, [`session_history`](#session-history), `skill` |
| `External` | MCP tools |

### Rules and matching

Rules live only in user and host configuration—never in project files—and take the form `Tool` or `Tool(pattern)`:

- **Path patterns**: `*` matches within one path segment and `**` crosses segments. `//` anchors an absolute path, `~/` anchors the home directory, and other patterns resolve relative to the working directory.
- **Command patterns**: `*` matches any text. Unquoted `&&`, `||`, `&`, `;`, `|`, and newlines split compound commands; redirections stay with their command.
- **Allow-rule eligibility**: Every command part must match. Calls are ineligible for allow rules or suggestions if they contain unclosed quotes, trailing escapes, quoted newlines, unescaped `$` expansions, ANSI-C quoting (`$'...'`), backticks, unquoted grouping delimiters, process substitutions (`<(` or `>(`), here-documents, here-strings (`<<<`), file redirections, or shell compound keywords (`!`, `if`, `for`, `while`, etc.). Descriptor duplications (`2>&1`, `>&2`, `<&0`) remain eligible.
- **Deny and ask matching**: May match any part (including its command word after unquoting, unescaping, assignments, or redirections). When the scanner cannot parse inside a group, here-document, or substitution, command-specific deny and ask rules apply conservatively across the whole call in every mode.

### Decision order and modes

`Permissions.decide` checks in order:

1. Matching deny rule -> deny.
2. `Plan` mode -> deny `Edit`, `Execute`, and `Sandboxed` calls.
3. Matching ask rule -> ask (except `ask_user`).
4. Matching allow rule -> allow.
5. Mode default:

| mode | default |
|---|---|
| `Default` | Allow `Agent`, `Harness`, and `Sandboxed`. Allow reads in the working directory, Session directory, and workspace memory directory. Allow edits in the working directory outside application data and `.git/hooks`. Ask otherwise. |
| `AcceptEdits` | Same decisions as `Default`. |
| `Plan` | Allow `Agent`, `Harness`, and in-scope reads. Ask otherwise. |
| `Auto` | Same as `Default` for allowed kinds; classify everything else. |
| `Bypass` | Allow all calls. |

Denied calls settle as `Denied` immediately. Asked calls record their reviewed working directory in `WaitingForPermission`, publish `Event.PermissionRequested`, and reply `Started`. Approval requires the working directory to match and executes in that directory; denial settles even if the directory changed.

In `Auto` mode, `AutoClassifier` sends one model request with the working directory, recent user messages, and the proposed call, expecting `ALLOW` or `BLOCK: <reason>`. Calls whose command or serialized arguments exceed 4,096 UTF-16 code units skip the classifier and ask directly. Any block, unexpected reply, failure, or timeout (30 seconds) falls back to asking. Classifier usage charges Session spend.

For "always allow" answers, `Permissions.suggest` generates an absolute path rule (`tool(//path)`), one rule per command part, or the bare tool name. It suggests nothing for ineligible commands or targets containing `*`.

## Delegation

`agent` spawns a child Session with the prompt as its first input. Its optional `tools` list can only narrow the parent's selected tools; other settings and permission rules are inherited. Children receive `agent` only below depth 3.

The child runs in the background. When its initial loop finishes, its final assistant text completes the spawning `agent` task, and the parent receives `Input(Task taskId, …)` (prefixed with the child Session ID). Follow-up completions after that task has settled—such as replies to `agent_send` or completions after a host restart—arrive as `Input(Agent child, …)`.

`agent_send` posts a follow-up message to a child Session and wakes it. `task_stop` stops any task in the calling Session or its descendants. Child spend also charges the root Session so one budget covers the whole tree.

## Session history

`session_history` is a read-only built-in that inspects any Session in the host's SQLite store. It runs in parallel with other `Harness` calls and is allowed by default in every mode (unless overridden by an ask or deny rule).

| `action` | behavior and limits |
|---|---|
| `list` | Lists Sessions newest activity first. Filters: `roots_only`, `since`/`until` (activity time), `workdir` (including descendants, relative to caller), `query` (ID, title, directory, or first-user preview), `include_closed` (default `true`). Limit: default 20, max 100. |
| `search` | Finds a required nonblank literal substring in visible message bodies across Sessions, newest first. Accepts `list` scope filters plus message filters. Returns Session/message IDs, timestamp, title, directory, and centered snippet. Limit: default 20, max 50. |
| `inspect` | Defaults to calling Session (override with `session_id`). Shows state, binding, spend, budget, context estimate, message/summary counts, up to 100 indented descendants, and up to 50 tasks (unfinished first, then newest completed) with state, arguments, timestamps, and output paths. |
| `read` | Defaults to calling Session (override with `session_id`). Reads attached messages in arrival order (or conversation order with `active_branch_only`). `compact` flattens previews to 240 UTF-16 code units per part/argument/outcome with exact-read hints. `message_id` anchors a window (`around`: 0–50 messages each side, no message filters allowed). Without an anchor, `query` filters whole messages. |

Both `search` and `read` match literal text with `OrdinalIgnoreCase`, using the FTS5 trigram index for queries of at least 3 Unicode scalars and a filtered sequence scan for shorter queries or NUL characters. Message filters for `search` and `read` are:

- `kinds`: nonempty array of distinct kinds from `user`, `assistant`, `result`, `summary`, `notice`, `agent`, `task`, `harness`, `session_start`.
- `errors_only`: failed, denied, and unknown tool results.
- `since`, `until`: inclusive ISO-8601 timestamps with explicit offset or `Z` on message creation time.

Reads number lines from 1 (`offset` starts at 1). Full reads default to 200 lines (max 500); compact reads fill the available character budget unless a smaller limit is requested. Search and read include pre-compaction messages and original stored tool results cleared by microcompaction; saved outputs and images show file references and stored previews.

All responses stay inline within `HostConfig.inlineChars` (default 30,000 characters) without creating saved files, reporting truncation or continuation offsets when cut short. Invalid arguments or missing IDs return tool failures.

## Questions

`ask_user` accepts a `question` (up to 8,000 characters) and up to 6 `options` (up to 60 characters each); users can always answer freely. A matching deny rule blocks the call, while ask rules are bypassed so the question opens directly.

The task enters `WaitingForAnswer` and replies `Started` immediately, showing `WaitingForUser` without blocking the model. `Host.Respond` settles it as `Returned "The user answered: …"` and wakes the Session with the task notification. `Host.Answer` rejects questions; crash recovery cancels open questions like other waiting tasks.

## Events

`HostConfig.publish` receives live `Event` values: `MessageAppended`, `Delta` (streamed text or visible reasoning), `TaskChanged`, `PermissionRequested`, `Retry`, and `SessionChanged`. Events report committed facts and live progress; storage remains the source of truth.

## Host configuration

| field | default | meaning |
|---|---|---|
| `model` | — | Resolves a `ModelAdapter` for a Session's settings. |
| `tools` | — | External tool adapters. Core automatically adds `agent`, `agent_send`, `task_stop`, `ask_user`, and `session_history`. |
| `instructions` | empty | Builds the instruction prefix for a Session. |
| `hooks` | no-op | Runs lifecycle hooks. |
| `rules` | none | Supplies current permission rules on each decision. |
| `permissionScope` | app data + memory paths | Defines protected and readable default-mode scopes. |
| `classifier` | none | `Auto` mode classifier; without one, `Auto` asks. |
| `clock` | UTC system clock | Time source for timestamps, retries, and metrics. |
| `home` | user home directory | Base path for `~/` permission patterns. |
| `publish` | no-op | Callback receiving live `Event` notifications. |
| `contextWindow`, `reservedOutput` | 200,000; 32,000 | Compaction threshold inputs. |
| `maxTasks` | 16 | Concurrent leaf tool slots per host. |
| `maxDepth` | 3 | Maximum child agent nesting depth. |
| `inlineChars` | 30,000 | Inline tool result size limit (including `session_history`). |
| `retryDelays` | 1, 2, 4, 8, 16 s | Backoff schedule for unstarted transient provider errors. |
| `classifierTimeout` | 30 s | Deadline for one `Auto` classifier request. |
| `onSessionCleared` | no-op | Releases adapter state on Session close, rewind, or delete. |

## Backup

`Backup.create` copies the SQLite database via the SQLite backup API along with all Session directories. `Backup.restore` copies a backup into a store directory. Both require an absent or empty destination, refuse overlapping source and destination paths, and fail while any host holds the store open.
