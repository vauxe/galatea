# Client protocol

This document defines how the terminal client and scripts talk to a host.
[Architecture](../ARCHITECTURE.md#clients) explains client roles; [Configuration](configuration.md#commands) defines launch modes and connection limits.

## Access

| access | representation |
|---|---|
| in-process client | Shared request and notification values, passed directly. |
| script standard input and output | Plain text lines or JSONL requests in; JSONL out. |
| attached client | Requests and notifications as UTF-8 NDJSON over one user-private Unix socket. |

The script client subscribes to its generated root selector before sending the first plain text message. Structured scripts send `subscribe` explicitly for live Session detail.
Several clients can display and operate one Session. The host orders accepted input by commit; a second window never creates a second loop.
Drafts, selection, and reading position stay local to each client.

## Synchronization

The protocol carries the agent core's records: Session snapshots, stored messages, and tasks. Clients derive what they display from them.
On connection the host sends `host` metadata, then a `session` snapshot for each open Session and any `startup_notice` notifications.
Attachment succeeds when the first nonblank line decodes as `host` metadata. The host queues the initial snapshots before registering the connection for live notifications.
Clients apply snapshots in arrival order and keep each startup notice by its host instance and index across reconnects.

Every connection starts unsubscribed and may subscribe to one Session. Only subscribers receive its stored `message` records, `task` changes, and provisional `delta` text. The terminal client subscribes to the selected conversation or draft and restores that subscription after reconnecting. Clients can list archived Sessions using the paged `sessions` request with `include_ended`.
Messages are identified by ID and change only when queued input joins the path, which resends it with its `parent`.
The path is the walk through `parent` links from its newest message; `sequence` orders arrival, not the path, because queued input keeps its arrival sequence.
A snapshot's `head` names the newest message on the active path. When the head is a message the client has not read, the client reads history after the newest message it holds, paging until it reaches the head; this repairs a reconnect or a missed notification.
When the head moves back to a message the client holds that a held message follows, the path was rewound: the client reloads the conversation, keeps local drafts, and drops provisional output. A branch that a rewind abandoned while the client was away leaves the path once the newer branch is read.

The host sends `host`, `startup_notice`, `quitting`, and live `session` snapshots to all connected clients. Other receipts and query results go to the requester.
A `delta` is provisional text of the model step that follows message `after`; the stored assistant message replaces it without duplication, and deltas can be lost on disconnection.
The host disconnects a slow client when its output queue fills or a write times out.

## Requests

Every JSON request has `kind` and a nonempty `id`. Unknown, duplicate, and wrongly typed members are refused before anything is accepted, and the refusal keeps the request ID.
Every request receives one answer: its result or a correlated `problem`. An unexpected handler fault also answers with a `problem`; only a storage or lifecycle failure stops the host.

| kind | purpose | answer |
|---|---|---|
| `subscribe` | Select one Session's live detail stream or unsubscribe. | `subscribed` |
| `host_status` | Read current host, Session, and unfinished task facts. | `host_status` |
| `delete_session` | Delete a Session and its descendants. | `deleted` |
| `message` | Add user text and attachments to a Session, creating a root Session when the selector is new. | `accepted` |
| `answer` | Answer a permission prompt. | `accepted` |
| `control` | Change a Session; see [Controls](#controls). | `accepted` |
| `sessions` | List Sessions, filtered and paged. | `sessions` |
| `rename` | Change a Session's display title. | `renamed` |
| `history` | Read conversation pages, record text, or an input draft. | `history` |
| `settings` | Read or edit saved defaults, or inspect capabilities. | `settings` or `capabilities` |
| `quit_agent` | Stop the host and all its Sessions. | `quitting` |

### Subscriptions

Send `session_id` as a stored Session ID or as a root selector. For a selector, the host can derive the canonical ID before the first message creates the Session. An omitted or null `session_id` unsubscribes. The `subscribed` reply carries the canonical `session_id` when set. The new subscription takes effect when the host queues the reply, before it processes the next ordinary request on this connection.

```json
{"kind":"subscribe","id":"s1","session_id":"main"}
{"kind":"subscribe","id":"s2","session_id":null}
```

### Host status and deletion

`host_status` takes only a request ID. Its `status` object contains the host instance and PID, uptime in milliseconds, connected client count, byte counts for the database, WAL and Session files, and running, pending and configured leaf slots. Each open Session row gives its canonical ID, selector, parent, title, working directory, model, run state, stepping flag, turn steps, consecutive tool failures, token spend, budget and last activity as Unix milliseconds. It includes unfinished tasks with their IDs, names, states and elapsed milliseconds when a start time exists. The host omits absent optional fields.

`delete_session` takes a `session_id` containing a canonical ID or root selector and an optional boolean `force` that defaults to false. The host refuses an open or active subtree unless forced. A `deleted` reply carries the canonical `session_id` and `deleted_count`, including the target and all descendants. See [Session lifecycle](agent.md#loop).

```json
{"kind":"host_status","id":"status-1"}
{"kind":"delete_session","id":"delete-1","session_id":"main","force":true}
```

### Messages

A message has `text`, optional `attachments` (local file paths the host copies into the Session, such as images), and a target.
File references stay in the text as `@path`; the agent reads them with its own tools and permissions.
A new root Session needs `session` (a selector) and an absolute existing `workdir`, with optional `model` and `reasoning_effort` overrides; an existing Session keeps its settings. The host refuses blank model and effort overrides.
`context_only` messages add local shell output as text without waking the model.
The host commits the message before confirming it. Redelivery with the same `id` and payload returns the original receipt; the same `id` with another payload is refused.
Input sent while a model step runs is queued and joins at the end of the step. Sending never interrupts work; use the `cancel` control.
A refusal leaves the client's draft intact. Acceptance does not prove that the model read the message.

```json
{"kind":"message","id":"m1","session":"main","text":"Run the tests.","workdir":"/work/project"}
```

### Controls

| control | members | effect |
|---|---|---|
| `cancel` | `session` | Interrupt the current model step. Background tasks continue. |
| `close` | `session` | Stop the Session's tasks and children and refuse new input. |
| `compact` | `session` | Summarize the active path now. Refused while a step runs. |
| `rewind` | `session`, `before_input` | Move the head to before the named user input; that input and later turns leave the active path. |
| `fork` | `session`, `selector`, optional `before_input` | Create a new Session from the active path, optionally ending before the named input. The receipt names the new Session. |
| `budget` | `session`, `tokens` | Set the Session's token budget; `0` removes it. |
| `bind` | `session`, optional `model`, `reasoning_effort` (null clears), `workdir`, `tools`, `permission_mode` | Change settings for the next model step; a new permission mode applies to the next permission decision. `tools` selects names from the host tool catalog. |

```json
{"kind":"control","id":"rewind-1","control":"rewind","session":"main","before_input":"entry_..."}
{"kind":"control","id":"fork-1","control":"fork","session":"main","selector":"alternative","before_input":"entry_..."}
```

The `input_draft` history view returns a user input's text, so a client can restore the draft after a rewind is accepted.

### Permission prompts and questions

A Session waiting for the user carries `question`. For an `ask_user` call, `text` and `options` are the model's question and choices, and any nonempty answer settles it.
A Session waiting for permission carries `question` with `id`, `text`, and `options`. The text includes the tool name, the working directory under review, and the call arguments. It is limited to 32,768 UTF-8 bytes.
A `bind` request that changes the working directory is refused while a permission prompt is open.
The choices are `Deny` and `Approve once`. When the call can be saved as a rule, the choices also include `Always allow` and the text names the rules it would add.
The question is the oldest open prompt; later prompts follow when it resolves.
An `answer` request has `session_id`, `question_id`, and `text`.
`Approve once` or `yes` approves the task. `Always allow` saves rules derived from the reviewed directory in the user configuration and approves the task. Both approvals require an open prompt and the reviewed directory to match the current directory. A failed save leaves the prompt open. `Deny` or `no` denies the task.
Other permission replies are refused and leave the prompt open. Ordinary messages do not answer prompts.

```json
{"kind":"answer","id":"a1","session_id":"main","question_id":"task_...","text":"Approve once"}
```

## Notifications

| kind | meaning |
|---|---|
| `host` | First notification. The `host` object carries the `instance` and a tagged `mode` (`standalone` or `shared`). |
| `session` | The current state of a Session in `snapshot`. |
| `startup_notice` | A host startup notice with `instance`, `index`, and `text`. |
| `message` | A stored message in `message` (below): input, an assistant turn, a tool result, a compaction summary, or a notice. |
| `task` | A task changed state; the task is in `task` (below). |
| `delta` | Provisional `text` of the step that follows message `after`. The boolean `reasoning` marks visible reasoning. |
| `accepted` | Input or a control committed: `session`, `input` (the history entry), and `sequence`. |
| `problem` | A refusal, failure, or host problem in the `problem` object. Its optional `id` correlates it with a request. |
| `quitting` | Shutdown was requested. The request ID identifies its requester and cleanup can still be running. |
| `subscribed` | The subscription request `id` and optional canonical `session_id`. |
| `host_status` | A request `id` and the `status` snapshot. |
| `deleted` | A request `id`, canonical `session_id`, and `deleted_count`. |
| `sessions`, `history`, `settings`, `capabilities` | Query results with a request `id` and typed `items`. |
| `renamed` | The renamed `session` and the request `id`. |

Every `problem` carries `code`; clients branch on it and show `text` to people.

| code | meaning |
|---|---|
| `invalid_request` | The request could not be decoded or failed validation. |
| `refused` | The host declined it because of current state or a rule. |
| `too_large` | A request or reply exceeds a size limit. |
| `unavailable` | The host is stopping, the request did not arrive in time, or a model retry is pending. |
| `internal` | An unexpected host fault; the host keeps serving other requests. |

[`protocol.schema.json`](../src/Galatea.App/Protocol/protocol.schema.json) is the machine-readable contract: a JSON Schema of every request and notification shape, generated from request records and the `Notification` union. A test fails when it no longer matches the code; regenerate it with `GALATEA_UPDATE_SCHEMA=1` after reviewing the change.
Both sides decode JSON strictly and refuse unknown members.

Host messages omit absent members and never contain `null`; a member the host always writes is required.
Requests accept `null` only where documented, including subscription targets, settings edits, and `bind` `reasoning_effort`.

### Session snapshots

| member | meaning |
|---|---|
| `session`, `selector`, `title`, `parent` | Identity, the name clients address, display title, and parent Session. |
| `state` | `idle`, `running`, `waiting` (a prompt is open), or `closed`. |
| `stepping` | Whether a model step is active. A Session can stay `running` while a background task runs alone. |
| `binding` | Model, reasoning effort, working directory, selected tools, and `permission_mode` (`default`, `acceptEdits`, `plan`, `auto`, or `bypass`). |
| `question` | The open permission prompt, when any. |
| `root`, `budget_limit`, `tokens_charged` | The root Session, which owns the budget, the budget, and recorded spend. A root's spend includes its children; a child's remaining budget is its root's limit less its root's spend. |
| `head` | The newest message on the active path, absent before the first message. |
| `context` | The context window and optional `estimated_tokens`. Live snapshots and queries for one `session_id` estimate input tokens using the active path and the instruction length last prepared for the working directory. Handshake and list snapshots omit the estimate. |
| `instance` | The publishing host. |

Each Session list entry carries a `snapshot`, `activity` text, a `priority` (0 needs attention, 1 runs, 2 rests), and `last_activity`.

### Messages and tasks

A stored message has `id`, `session`, `parent`, `sequence`, and a tagged `body`.

| body kind | members |
|---|---|
| `input` | `source`, `content`, and `queued`. The source is a tagged object of kind `user`, `agent` with a `session`, `task` with a `task`, or `harness` with a `name`. |
| `assistant` | `content`, optional visible `reasoning`, and `tool_calls` with each call's `id`, `name`, `arguments`, `arguments_complete`, and optional `subject`. |
| `result` | `call_id` and a tagged `reply`. A `finished` reply carries an `outcome`. A `started` reply carries a `task` ID. |
| `summary`, `notice` | `content` with `text` and `complete`. |

Input and assistant content carry up to 32 `parts`, the original `part_count`, and a `complete` flag. An incomplete preview omits parts or cuts text, reasoning, or arguments. Use `record_text` to read the full text.
A part is a tagged object. A `text` part carries `text`. An `image` carries a file `reference` and `media_type`. A `saved` text part carries a file `reference` and `preview`. File references include `byte_length` when available.

A task has `id`, `session`, `call_id`, `name`, `arguments`, tagged `state`, an optional `started_at_ms`, and `summary`.
The state is `pending`, `waiting`, `running`, or `done`. A `done` state carries an `outcome` with `text`, `complete`, and a `kind` of `returned`, `failed`, `denied`, `cancelled`, or `unknown`.
A summary has `action` (a short verb phrase) and optional `subject` and `outcome`. The host derives it from the tool's arguments and result; clients show it as text and never parse it.
A permission prompt's `question.id` names the call it gates: the issuing assistant message ID and the call ID joined by `/`.

## History

`history` requires `session_id` and a `view` of `conversation`, `record_text`, or `input_draft`. Each view accepts its own members. History reads never start model execution.
The reply's `items` is a tagged object containing the `page`, `slice`, or `draft` for the requested view.
A conversation reply carries messages of the active path, oldest first, and the tasks they refer to. A query can specify an exclusive `after` store position. The first page captures the current history position. Its cursor continues toward older messages at that position and expires if a rewind changes the path after that position. A search matches message text and keeps the turn that issued a matching result.
`record_text` reads one field of a message or call in UTF-8 byte ranges.
Pass the message ID in `record`, or a call key formed by joining the assistant message ID and call ID with `/`.
The `field` defaults to `text`. Use `reasoning` for an assistant message's visible reasoning, `arguments` for call arguments, or `part:<index>` for an individual message part.
The reply identifies the same `record` and `field`.
The host aligns text slices to UTF-8 character boundaries. The byte length of `text` is `range_end - range_start`, and `complete` is true exactly when `range_end` reaches `total_bytes`. Saved text parts use the same `record_text` view.

The protocol has no file-browsing operations. A client runs on the same machine as its host and completes `@path` references by listing the working directory itself.

## Settings

A settings read returns optional `saved` and `effective` provider settings, optional project defaults for a `workdir`, and the saved configuration version. A missing provider is omitted.
An edit names that version; omitted fields stay unchanged and `null` removes a saved value. The complete candidate is validated before an atomic replacement. Saved defaults apply after a restart.
`values.kind` accepts `anthropic`, `openai`, `openai-compat`, and `chatgpt`. Setting a kind creates the model object when absent and fills in the provider defaults. Other model edits require a configured kind. Setting `kind` to `null` clears the model object when the batch has no other non-null values.
Capability inspection lists the tools a Session can select from the configured adapters and core built-ins.
Each entry has a unique tool `name`, a `description`, a `source`, and a boolean `selected` that reflects the Session binding.
Descriptions come from the tool definition and are limited to 1,024 UTF-8 bytes. MCP tools identify their configured server by name.
Inspection never invokes a tool or a model and never exposes credentials.

## Local access

All connected clients act for the same user and can inspect every Session in the store. Session IDs route requests; they are not user identities.
The operating system enforces access to the owner-only socket and data directory. In-process clients pass typed values directly.
Each socket line is limited to 1 MiB before decoding. Blank lines are ignored. An invalid request object receives a `problem` carrying its request ID when one can be decoded. The host closes a connection after invalid UTF-8 or an oversized frame.
Ordinary requests execute in order per connection. `quit_agent` can interrupt pending work and sends `quitting` before closing the connection.
