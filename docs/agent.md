# Agent core

`src/Galatea.Agent` runs Sessions: it stores the conversation, builds model requests, decides permissions, runs tasks, and recovers interrupted work.
[Architecture](../ARCHITECTURE.md) explains why the core has this shape; this document defines its contracts.
The core depends on no other Galatea assembly. App supplies model and tool adapters through `HostConfig`.

## Types

| type | meaning |
|---|---|
| `Session` | ID, parent and root, title, head message, `Settings`, recorded spend, optional budget, and whether it is closed. |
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

`Store` opens `<data>/agent/agent.sqlite` in WAL mode with a 10-second busy timeout, full synchronous writes, and foreign keys.
Reads use deferred transactions, so they can run while another host writes. Writes use immediate transactions.
Every open holds a shared lock on `store.lock`; backup and restore take it exclusively.
The schema version is SQLite `user_version` 2. The host refuses incompatible stores before changing the database.

```sql
sessions(id, parent_id, root_id, title, head_id, settings, spent, budget, closed, created_at)
messages(seq, id, session_id, parent_id, client_id, client_digest, origin_id, queued, body, created_at)   -- UNIQUE(session_id, client_id)
tasks(id, session_id, turn_id, call_id, name, arguments, state, output, started_at, finished_at)
```

- `Append` adds a message as the new head. `Queue` stores input with `queued = 1` and no parent while a model step runs; `AttachQueued` links queued input under the head at the step's end.
- A client request carries an ID and a digest of its payload. Redelivery with the same ID and digest returns the stored message; the same ID with another digest is refused.
- `Path` walks from the head through parents. `Log` returns every message of a Session in sequence order.
- `Observe` reads a Session, its log, and its tasks in one deferred transaction.
- `MoveHead` implements rewind. Fork copies the kept path into a new Session.
- A child agent input records its initiating turn in `origin_id`. Compaction preserves it when copying trailing inputs.
- A task records its issuing assistant message in `turn_id`.
- Each Session has a directory `<data>/agent/sessions/<id>/`. Task output streams to `tasks/<task>.out` there; saved results and attachments live beside it.
- Nothing is deleted automatically. `Delete` removes a Session's rows and directory.

## Ownership and recovery

`Ownership.TryClaim` takes `<data>/agent/owners/<root>.lock` exclusively and records the claiming host's name in `<root>.holder`.
The lock is the authority; the holder file is a hint that other hosts use to name the owner.
A host appends to a Session only while it owns the Session's root. Children run in their root's host.

Claiming a root runs recovery for the root and its descendants (`Recovery.plan`, a pure function, then `Recovery.apply`):

- `Running` tasks become `Unknown "The host stopped before this task finished."`.
- `Pending`, `WaitingForPermission`, and `WaitingForAnswer` tasks become `Cancelled`.
- Unanswered calls of the latest assistant turn receive their results from tasks issued by that turn. A call without a task receives a cancelled result.
- A task whose call was answered with a handle produces a notification if the active branch has no report for it. A report already queued for delivery is kept.

Recovery reads and updates each Session in one write transaction. Nothing is replayed.

## Context

`Context.build` composes a `ModelRequest` from the instruction prefix, the offered tool specs, and the active path: the walk from the head back to the latest `Summary`.
The prefix is supplied on every request, so compaction never loses instructions.
`Context.estimate` approximates input tokens from characters, anchored on the provider's last reported input usage.

A step compacts first when the estimate plus the reserved output tokens reaches the model's context window (`Context.needsCompaction`).
Compaction sends the path with fixed summary instructions. It inserts a `Summary` after the message preceding the trailing inputs, then copies those inputs after the summary in order. The new parent chain contains each trailing input once.
A provider `ContextLimit` failure compacts once and retries. A failed compaction appends a notice and stops the step.
A client can request compaction at any time (`Host.Compact`).

## Loop

One Session has at most one model step in flight. The pure decisions live in `Loop` and `HostState`; `Host` applies them.

1. Input, a task notification, or a permission answer wakes the Session. If a step is running, the wake is recorded and handled at its end.
2. Queued input attaches. If the head needs no reply, the Session becomes idle.
3. If the Session's or its root's spend has reached its budget, the host appends `Notice "The Session budget is spent."` and stops.
4. The host compacts if needed, then streams the model turn and publishes text deltas.
5. Provider failures of kind `RateLimit` or `Unavailable` that did not start retry after 1, 2, 4, 8, and 16 seconds, honoring `retryAfter`; each retry publishes `Event.Retry`. Other failures append a notice and stop.
6. The host appends the assistant turn and charges its usage to the Session and, for a child, to its root.
7. Each call uses the Session settings in effect when streaming ends. The host decides permission (see [Permissions](#permissions)), records the task, and starts it when allowed. At most 16 tasks run per host. Further tasks wait as `Pending`.
8. The host waits for each task up to its adapter's inline window, then appends one `Result` per call: `Finished` with the outcome, or `Started` with the task and its output file.
9. A turn with calls starts another step; a turn without calls ends the loop.

Text results longer than 30,000 characters are saved to a Session file; the result keeps a 2,000-character preview (`Loop.saveLarge`).
When a task that replied `Started` finishes, the host appends `Input(Task id, …)` naming the task, its outcome, and its output file, and wakes the Session.

Interrupt cancels the current model step and appends `Notice "Interrupted."`. Background tasks continue.
`StopTask` cancels one task. `StopAll` cancels every task of a Session. Close marks the Session and its descendants closed before cancelling their loops and tasks. Closed Sessions refuse input and suppress late notifications and wakes.
Rewind moves the head to an earlier message and detaches queued input. Later messages remain available in the log.
Rewind cancels unfinished tasks from abandoned turns. It also closes and stops children spawned or woken by those turns and their descendants.
When a pending task acquires a slot, the host checks that its issuing turn is still on the active branch before starting it.

## Permissions

Each tool adapter declares a `ToolKind` and extracts a `Target` (a path, a command, or nothing) from its arguments.

| kind | tools |
|---|---|
| `Read` | `read` |
| `Edit` | `edit`, `write` |
| `Execute` | `shell` on the host |
| `Sandboxed` | `shell` in a Docker Sandbox |
| `Agent` | `agent`, `agent_send` |
| `Harness` | `task_stop`, `ask_user`, `skill` |
| `External` | MCP tools |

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
| `Default` | Allow `Agent`, `Harness`, `Read` inside the working directory or the Session directory, and `Sandboxed`. Ask otherwise. |
| `AcceptEdits` | As `Default`, and allow `Edit` inside the working directory. |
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
`agent_send` sends a follow-up message to a child Session and wakes it. `task_stop` can stop a task in the calling Session or any descendant, provided this host owns the root.
A child's spend also charges its root, so the root's budget covers the whole tree.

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
| `tools` | — | Tool adapters; the core adds `agent`, `agent_send`, and `task_stop`. |
| `instructions` | empty | Instruction prefix for a Session. |
| `rules` | none | Permission rules, read on each decision. |
| `classifier` | none | `Auto` classifier. Without one, `Auto` asks. |
| `contextWindow`, `reservedOutput` | 200,000; 32,000 | Compaction threshold inputs. |
| `maxTasks` | 16 | Running tasks per host. |
| `maxDepth` | 3 | Child agent depth. |
| `inlineChars` | 30,000 | Inline result size. |
| `retryDelays` | 1, 2, 4, 8, 16 s | Provider retry schedule. |
| `classifierTimeout` | 30 s | `Auto` classifier deadline. |
| `holder` | none | Name recorded beside each claimed root. |

## Backup

`Backup.create` copies the database with the SQLite backup API and copies the Session directories.
`Backup.restore` copies a backup into a store directory. Each operation requires an absent or empty destination and refuses overlapping source and destination paths. Both refuse while any host has the store open.
