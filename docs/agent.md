# Agent core

`src/Galatea.Agent` runs Sessions: it stores the conversation, builds model requests, decides permissions, runs tasks, and recovers interrupted work.
[Architecture](../ARCHITECTURE.md) explains why the core has this shape; this document defines its contracts.
The core depends on no other Galatea assembly. App supplies model and tool adapters through `HostConfig`.

## Types

| type | meaning |
|---|---|
| `Session` | ID, parent and root, title, selector, head message, `Settings`, recorded spend, optional budget, and whether it is closed. |
| `Settings` | Model, reasoning effort, working directory, selected tool names, and `PermissionMode`. |
| `Message` | ID, Session, parent message, time, and a `MessageBody`. |
| `MessageBody` | `Input` (source and parts), `Assistant` (one model turn), `Result` (the reply to one tool call), `Summary` (compaction boundary), or `Notice` (harness notice). |
| `Source` | `User`, `Agent` (a child Session), `Task` (a task notification), or `Harness` (a named harness function). The model sees the source. |
| `Part` | `Text`, `Image` (a Session file), or `Saved` (a Session file with an inline preview). |
| `TaskRecord` | One tool invocation or child agent: call, state, output file, and times. |
| `TaskState` | `Pending`, `WaitingForPermission` with the reviewed working directory, `WaitingForAnswer` for a question, `Running`, or `Done` with an `Outcome`. |
| `Outcome` | `Returned` parts, `Failed`, `Denied`, `Cancelled` (never started or stopped before it started), or `Unknown` (started; result not observed). |
| `TaskReply` | `Finished` outcome, or `Started` with the task ID and output file when the task outlives its inline wait. |

Session display state is derived, never stored (`Loop.sessionState`): `Closed`, `WaitingForUser` while a permission prompt is open, `Running` while a model step or task is active, otherwise `Idle`.

## Store

`Store` opens separate, unpooled read-only and read/write connections to `<data>/agent/agent.sqlite` in WAL mode. Both connections use a 10-second busy timeout and serialize their own transactions.
Reads use deferred transactions and hold a committed snapshot while writes proceed. The writer uses immediate transactions, full synchronous writes, and foreign keys.
Every open holds a shared lock on `store.lock`; backup and restore take it exclusively.
The schema version is SQLite `user_version` 4. The host refuses incompatible stores before changing the database.

```sql
sessions(id, parent_id, root_id, title, selector, head_id, settings, spent, budget, closed, created_at, needs_recovery, last_activity_at)
messages(seq, id, session_id, parent_id, client_id, client_digest, origin_id, queued, kind, has_error, body, created_at)   -- UNIQUE(session_id, client_id)
messages_fts(body_text)  -- FTS5 trigram, rowid = messages.seq
tasks(id, session_id, turn_id, call_id, name, arguments, state, done, output, started_at, finished_at)
```

- `Append` adds a message as the new head. `Queue` stores input with `queued = 1` and no parent while a model step runs; `AttachQueued` links queued input under the head at the step's end.
- A client request carries an ID and a digest of its payload. Redelivery with the same ID and digest returns the stored message; the same ID with another digest is refused.
- `Path` walks from the head through parents to the latest summary. `ActiveBranch` continues through summaries to the root. `Log` returns every message of a Session in sequence order.
- `Observe` reads a Session, its log, and its tasks in one deferred transaction.
- `ObserveSummaries` returns Session metadata in indexed activity order for client listings, the handshake, and `session_history`. The handshake and host status request open Sessions only. Listings choose whether to include closed Sessions. Each row reads indexed unfinished tasks and a single preview from the first user input on the current branch or the first queued user input. Creation time supplies activity for an empty Session.
- `ObserveActive` reads the same metadata and one Session's active path from the latest Summary onward, including queued input. Opening a Session and publishing its live snapshot use this path for the context estimate.
- `HasUnfinishedTasks` checks the partial index of unfinished tasks for work in open Sessions when no model step is active.
- `DirectChildren` and `Descendants` use the parent index. Rewind updates the activity time to the new head or the Session's creation time. Fork copies the kept path into a new Session.
- A child agent input records its initiating turn in `origin_id`. Compaction preserves it when copying trailing inputs.
- A task records its issuing assistant message in `turn_id`. Its `done` flag tracks settlement.
- Each message insert indexes the visible body from `Transcript.formatBody` in the same transaction. Attaching a queued message makes its existing index row searchable. Subtree deletion removes the corresponding index rows in the delete transaction.
- A root selector lives in the Session's SQLite row. Message classification lets the store select previews, summaries, and observations without decoding entire transcripts.
- Session files live in `<data>/agent/sessions/<id>/`. Task output streams to `tasks/<task>.out` there; saved results and attachments live beside it.
- Nothing is deleted automatically. `Store.Delete` removes a Session tree's rows and directories, and returns all removed Session IDs.

## Host startup and recovery

The application holds `supervisor.lock` before opening the Store and keeps it through shutdown. That host executes all Sessions in the Store, including children.
See [Background host](configuration.md#background-host) for the host and client lifetimes.

At startup, `Host` uses the partial index on `needs_recovery` to find Sessions with work to verify. Creating unfinished tasks or appending a turn with tool calls or a background task handle sets the flag in the same transaction. Rewind also flags a Session when the new branch can expose unfinished work.

- `Running` tasks become `Unknown`. Interrupted child-agent tasks also tell the parent to inspect or read the child Session with [`session_history`](#session-history) before using `agent_send` or starting another child.
- `Pending`, `WaitingForPermission`, and `WaitingForAnswer` tasks become `Cancelled`.
- Unanswered calls of the latest assistant turn receive their results from tasks issued by that turn. A call without a task receives a cancelled result.
- A task whose call was answered with a handle produces a notification if the active branch has no report for it. A report already queued for delivery is kept.

Recovery reads one candidate's active branch, queued task notifications, and tasks at a time. It clears the flag in the same transaction as its repairs. When a loop goes idle, the host clears the flag only if the Session has no unfinished tasks and the recovery plan finds no missing results or notifications. The host waits for explicit input before running any more work.

## Context

`Context.build` composes a `ModelRequest` from the instruction prefix, the offered tool specs, and the active path: the walk from the head back to the latest `Summary`.
The host freezes the rendered prefix on the Session's first request and orders offered tools by ordinal name.
Estimates use the same frozen prefix as requests. A working directory change, successful full Summary, rewind, or close invalidates the snapshot. When the host adds an entry with at least 256 snapshots already cached, it evicts snapshots for Sessions without a running step.

When estimated input plus reserved output reaches the model's context window, the host first tries microcompaction without a model call.
It leaves the last six messages alone and finds the most recent finished tool result larger than 1,000 characters before them.
The host pins that message ID. Model requests replace each oversized finished result through the cutoff with a fixed placeholder that gives its message ID and points to [`session_history`](#session-history). Each message ID, parent, and tool call ID stays the same.
Subsequent steps reuse the cutoff and placeholders until the context reaches the window again. A Summary, rewind, or close clears the cutoff. SQLite preserves the original results.
The host estimates a microcompacted request from its own contents because reported usage can still include the cleared results.
A new cutoff must leave estimated input plus reserved output strictly below 80% of the context window to avoid full compaction.

Full compaction asks for a continuation summary with **Goal**, **Decisions and constraints**, **Progress**, and **Next steps** sections. The prompt asks the model to keep exact file paths, identifiers, commands, and short code snippets where they matter.
The host adds up to ten unique paths from recent `read`, `edit`, and `write` calls in the full path to the summary, followed by a hint to use `session_history`. It inserts the `Summary` before the trailing inputs and copies those inputs after it in order. The new parent chain contains each trailing input once.
Both compaction paths use SQLite as the source for earlier conversation and results.

An ordinary request that hits `ContextLimit` before generation starts can request a full summary and then retry once. A summary request that hits the same error can retry up to twice. It first uses microcompaction if it can clear older results and has not already done so. Otherwise it drops the oldest half of the request path, advancing past any leading tool results. A retry requires a nonempty, shorter suffix when trimming. A failed compaction appends a notice and stops the step.
A client can request a full Summary at any time (`Host.Compact`).

## Loop

One Session has at most one model step in flight. The pure decisions live in `Loop` and `HostState`; `Host` applies them.

1. Input, a task notification, or a permission answer wakes the Session. If a step is running, the wake is recorded and handled at its end.
2. Queued input attaches. If the head needs no reply, the Session becomes idle.
3. If the Session's or its root's spend has reached its budget, the host appends `Notice "The Session budget is spent."` and stops.
4. The host compacts if needed, then streams the model turn and publishes text deltas.
5. Provider failures of kind `RateLimit` or `Unavailable` that did not start retry after 1, 2, 4, 8, and 16 seconds, honoring `retryAfter`; each retry publishes `Event.Retry`. Other failures append a notice and stop.
6. The host appends the assistant turn and charges its usage to the Session and, for a child, to its root.
7. Each call uses the Session settings in effect when streaming ends. The host decides permission (see [Permissions](#permissions)), records the task, and starts it when allowed. Leaf adapters such as file, shell, Skill, and MCP tools share `maxTasks` slots per host. Further leaf tasks wait as `Pending`. The built-in coordination and history tools run independently of those slots, so a waiting parent leaves them available for its children.
8. Consecutive `Read`, `Agent`, and `Harness` calls share a parallel batch. Each other call gets its own batch. The host waits for inline adapters in the current batch before starting the next. An adapter with a zero wait starts in the background and returns its handle immediately. The final batch uses each adapter's inline window. Child agents and prompts for user input also return handles immediately. The host appends one `Result` per call in the assistant's original order. An interrupt ends the wait and records cancelled results for calls that were skipped.
9. A turn with calls starts another step. A turn without calls ends the loop when the Stop hook allows it or the revision cap is reached.

Text results longer than 30,000 characters are saved to a Session file; the result keeps a 2,000-character preview (`Loop.saveLarge`).
When a task that replied `Started` finishes, the host appends `Input(Task id, …)` naming the task, its outcome, and its output file, and wakes the Session.

Interrupt cancels the current model step and appends `Notice "Interrupted."`. Background tasks continue.
`StopTask` cancels one task. `StopAll` cancels every task of a Session. Close marks the Session and its descendants closed before cancelling their loops and tasks. Closed Sessions refuse input and suppress late wakes.
Rewind moves the head to an earlier message and detaches queued input. Later messages remain available in the log.
Rewind cancels unfinished tasks from abandoned turns. It also closes and stops children spawned or woken by those turns and their descendants.
Before starting a task, the host checks that its issuing turn is still on the active branch. When a Session closes or rewinds, the host calls `onSessionCleared`.

`Host.RuntimeMetrics()` returns the host start time, running and pending leaf counts, and slot capacity. The host counts model steps until a Session's loop goes idle. It counts consecutive failed or unknown tool outcomes until a tool returns successfully. `Host.SessionMetrics(id)` reads both Session counters under the host gate. Closing, rewinding, and deleting a Session clear both counters.

`Host.Delete` checks the target and all descendants. An open Session, a model step, or an unfinished task requires force. Forced deletion closes the subtree and requests cancellation before it removes saved files. The host waits up to five seconds for work in the subtree to exit. If work is still stopping, the Session remains closed and the user can retry. Deletion clears live host state and calls `onSessionCleared` for every removed ID.

### Lifecycle hooks

`SessionStart` runs before the first model step of a new Session. Nonempty successful output becomes a harness input with source `hook:session_start`.
The host records execution in memory before invoking the hook. On startup it checks saved assistant turns and prior SessionStart feedback before running it.
`PreToolUse` runs before permission evaluation. A block records a denied result for that call.
`PostToolUse` runs after tool execution. Nonempty output adds feedback to a returned or failed result before the host saves it.
`Stop` runs after an assistant turn without calls. A block adds a `hook:stop` harness input and requests another turn, up to three consecutive blocks.
New user input, a tool call, or an interrupt resets that count.
[Execution](execution.md#lifecycle-hooks) defines how user commands supply these outcomes.

## Permissions

Each tool adapter declares a `ToolKind` and extracts a `Target` (a path, a command, or nothing) from its arguments.

| kind | tools |
|---|---|
| `Read` | `read` |
| `Edit` | `edit`, `write` |
| `Sandboxed` | `shell` in the [workspace write sandbox](execution.md#workspace-write-sandbox) |
| `Agent` | `agent`, `agent_send` |
| `Harness` | `task_stop`, `ask_user`, [`session_history`](#session-history), `skill` |
| `External` | MCP tools |

The file tools resolve symbolic links before extracting their permission targets.

A rule is `Tool` or `Tool(pattern)`. Path patterns use `*` within a segment and `**` across segments; `//` starts an absolute path, `~/` the home directory, and other patterns are relative to the working directory.
Command patterns use `*` for any text. Outside quotes, `&&`, `||`, `&`, `;`, `|`, and newlines separate command parts. Redirections stay with their command.
Allow rules require every part to match. An unclosed quote, trailing escape, newline inside quotes, unescaped dollar expansion, backtick substitution, unquoted group delimiter, here-document, or file redirection makes the entire call ineligible for allow rules and suggestions. Descriptor duplications such as `2>&1`, `>&2`, and `<&0` remain eligible.
Deny and ask rules can match any part, including its command word after quote and escape removal and after shell assignments or redirections. When the scanner cannot resolve the commands within a group, here-document, or substitution, command-specific deny and ask rules apply conservatively to the entire call in every mode.

`Permissions.decide` applies, in order:

1. A matching deny rule denies.
2. `Plan` mode denies `Edit`, `Execute`, and `Sandboxed` calls.
3. A matching ask rule asks, except for `ask_user`.
4. A matching allow rule allows.
5. The mode default applies.

| mode | default |
|---|---|
| `Default` | Allow `Agent`, `Harness`, and `Sandboxed`. Allow reads in the working directory, the Session directory, and the workspace memory directory. Allow edits in the working directory outside application data and `.git/hooks`. Ask otherwise. |
| `AcceptEdits` | Same decisions as `Default`. |
| `Plan` | Allow `Agent`, `Harness`, and reads in scope. Ask otherwise. |
| `Auto` | As `Default` for allowed kinds; classify everything else. |
| `Bypass` | Allow. |

A denied call finishes as `Denied` without starting. An asked call records its reviewed working directory in `WaitingForPermission`, publishes `Event.PermissionRequested`, and replies `Started`.
The host requires the same working directory at approval and uses it for execution. Denial settles the prompt even if the directory changed.

In `Auto` mode, `AutoClassifier` sends one model request with the working directory, the user's recent messages, and the proposed call, and expects `ALLOW` or `BLOCK: <reason>`.
If the command or serialized arguments exceed 4,096 UTF-16 code units, the host asks the user without invoking the classifier.
Any other reply, a block, a failure, or no answer within 30 seconds asks the user. Classifier usage counts toward Session spend.

`Permissions.suggest` derives the allow rules for an "always allow" answer: the absolute path (`tool(//path)`), one rule per part of a compound command, or the whole tool when the call names no target.
It suggests nothing for commands ineligible for allow rules or for targets containing `*`, which a pattern would read as a wildcard. A suggested command rule matches the text of the command part it came from. Deny and ask rules take precedence.

Rules come from user and host configuration. Project files cannot supply them.

## Delegation

`agent` starts a child Session with the prompt as its first input. Its `tools` argument narrows the parent's selection; a child cannot add tools.
The child inherits the parent's other settings and the host's rules. Children are offered `agent` only below depth 3.
The child runs in the background. When its loop ends, its final assistant text becomes the task outcome, and the parent receives it as `Input(Agent child, …)`.
`agent_send` sends a follow-up message to a child Session and wakes it. `task_stop` can stop a task in the calling Session or any descendant.
A child's spend also charges its root, so the root's budget covers the whole tree.

## Session history

`session_history` is a read-only built-in that can inspect any Session in the host's SQLite store. It can run in parallel with other `Harness` calls. Every mode allows it by default, and user configuration can deny it or require approval.

| `action` | arguments and result |
|---|---|
| `list` | Lists Sessions in descending activity order. `roots_only` selects Sessions without a parent. `since` and `until` bound the last activity time, which defaults to creation for an empty Session. `workdir` includes its descendants and resolves relative to the caller. `query` matches the ID, title, directory, or first-user preview. `include_closed` defaults to true. The default limit is 20 Sessions and the maximum is 100. |
| `search` | Finds a required nonblank literal substring in visible message bodies across Sessions. It accepts the same Session scope as `list`. Message filters narrow the hits. Each hit gives the Session and message IDs, timestamp, title, directory, and a centered snippet. Newer arrivals come first. The default limit is 20 hits and the maximum is 50. |
| `inspect` | Shows state, binding, spend, budget, context estimate, and message and summary counts. The indented tree shows up to 100 descendants in parent order. Up to 50 tasks follow, with unfinished tasks first and completed tasks in reverse finish order. Each task shows its state, arguments, available timestamps, and its absolute output path when the file exists. |
| `read` | Reads attached messages in arrival order. `active_branch_only` follows the current head back through compaction and returns that branch in conversation order. `compact` flattens each preview and retains up to 240 UTF-16 code units per part, argument, or outcome, with an exact-read hint for omitted text. `message_id` marks an anchor. Optional `around` includes 0 to 50 messages on either side, clamped to the selected history. |

`inspect` and `read` default to the calling Session. Supply `session_id` to select another. In a read without an anchor, `query` selects whole messages by visible body. Both search and read compare literal text with `OrdinalIgnoreCase`. The trigram index supplies candidates for queries of at least three Unicode scalars. Shorter literals and literals containing NUL use a filtered sequence scan. Every candidate passes the same comparison before it counts as a hit.

`search` and `read` accept the following message filters. `kinds` takes a nonempty array of distinct names from `user`, `assistant`, `result`, `summary`, `notice`, `agent`, `task`, `harness`, and `session_start`. `errors_only` selects failed, denied, and unknown tool results. `since` and `until` bound message creation time inclusively. All time filters take ISO-8601 timestamps with an explicit offset or `Z`. Read an anchor with its context by omitting all message filters, including `query`. The optional `list` and `read` queries treat blank text as absent. Invalid arguments and missing IDs produce tool failures.

Reads number lines from 1. `offset` starts at 1. Full reads default to 200 lines with a maximum of 500. Compact reads use the available character budget unless a smaller line limit is supplied. Use the reported offset to continue with the same selection and view.
Search and read include messages from before compaction and original stored tool results cleared from model context. Saved outputs and images appear as file references with their stored previews where available.

Every response uses `HostConfig.inlineChars` (default 30,000 characters) and stays inline without creating saved result files. `list` and `inspect` report truncation when the limit omits entries or lines. `search` reports when more matches exist. `read` reserves space for the next offset and can stop before its requested line limit. If the first line on a page is too long to fit, `read` truncates it and advances to the following line. A small configured limit can also shorten the truncation notice or continuation text.

## Questions

`ask_user` takes a `question` (at most 8,000 characters) and up to 6 `options` (at most 60 characters each); the user can always answer freely.
A matching deny rule blocks the call. In every mode, `ask_user` bypasses ask rules and opens the question directly. The task enters `WaitingForAnswer` and replies `Started` at once, so the Session shows `WaitingForUser` while the model can continue.
`Host.Respond` settles the task as `Returned "The user answered: …"`, and the answer reaches the model as the task notification. Invalid arguments fail the call with the reason.
`Host.Answer` refuses a question; recovery cancels an open question like any waiting task.

## Events

`HostConfig.publish` receives `Event` values: `MessageAppended`, `Delta` (streamed text or reasoning), `TaskChanged`, `PermissionRequested`, `Retry`, and `SessionChanged`.
Events describe committed facts or live progress; storage remains the source of truth.

## Host configuration

| field | default | meaning |
|---|---|---|
| `model` | — | Adapter for a Session's settings. |
| `tools` | — | Tool adapters. The core adds `agent`, `agent_send`, `task_stop`, `ask_user`, and `session_history`. |
| `instructions` | empty | Instruction prefix for a Session. |
| `hooks` | continue without feedback | Runs a lifecycle hook event. |
| `rules` | none | Permission rules, read on each decision. |
| `classifier` | none | `Auto` classifier. Without one, `Auto` asks. |
| `contextWindow`, `reservedOutput` | 200,000; 32,000 | Compaction threshold inputs. |
| `maxTasks` | 16 | Concurrent leaf tool tasks per host. |
| `maxDepth` | 3 | Child agent depth. |
| `inlineChars` | 30,000 | Inline tool result size in characters, including [Session history](#session-history) responses. |
| `retryDelays` | 1, 2, 4, 8, 16 s | Provider retry schedule. |
| `classifierTimeout` | 30 s | `Auto` classifier deadline. |
| `onSessionCleared` | no action | Releases adapter state when a Session closes, rewinds, or is deleted. |

## Backup

`Backup.create` copies the database with the SQLite backup API and copies the Session directories.
`Backup.restore` copies a backup into a store directory. Each operation requires an absent or empty destination and refuses overlapping source and destination paths. Both refuse while any host has the store open.
