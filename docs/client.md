# Client protocol

This document defines how the terminal client and scripts talk to a host.
[Architecture](../ARCHITECTURE.md#clients) explains client roles; [Configuration](configuration.md#commands) defines launch modes and connection limits.

## Access

| access | representation |
|---|---|
| in-process client | Shared request and notification values, passed directly. |
| script standard input and output | Plain text lines or JSONL requests in; JSONL out. |
| attached client | JSON requests over loopback HTTP and an NDJSON event stream, authorized by the host's access key. |

Plain text input maps to a message. The meanings of requests and notifications do not depend on the transport.
Several clients can display and operate one Session. The host orders accepted input by commit; a second window never creates a second loop.
Drafts, selection, and reading position stay local to each client.

## Synchronization

The protocol carries the agent core's records: Session snapshots, stored messages, and tasks. Clients derive what they display from them.
On connection the host sends `host` metadata, then a `session` snapshot for every Session.
Snapshot notifications and Session queries share one validation. Snapshots are applied in arrival order.

Every stored message arrives as a `message` notification and every task change as a `task` notification, so a connected client holds the conversation as it grows.
Messages are identified by ID and change only when queued input joins the path, which resends it with its `parent`.
The path is the walk through `parent` links from its newest message; `sequence` orders arrival, not the path, because queued input keeps its arrival sequence.
A snapshot's `head` names the newest message on the active path. When the head is a message the client has not read, the client reads history after the newest message it holds, paging until it reaches the head; this repairs a reconnect or a missed notification.
When the head moves back to a message the client holds that a held message follows, the path was rewound: the client reloads the conversation, keeps local drafts, and drops provisional output. A branch that a rewind abandoned while the client was away leaves the path once the newer branch is read.

Live notifications go to every connected client; receipts and query results go only to the requester.
A `delta` is provisional text of the model step that follows message `after`; the stored assistant message replaces it without duplication, and deltas can be lost on disconnection.
A slow client is disconnected rather than blocking work.

A Session that another live host runs carries `owner_host`. Its snapshot is current when read; this host does not stream the other host's changes.

## Requests

Every JSON request has `kind` and a nonempty `id`. Unknown, duplicate, and wrongly typed members are refused before anything is accepted, and the refusal keeps the request ID.
Every request receives one answer: its result or a correlated `problem`. An unexpected handler fault also answers with a `problem`; only a storage or lifecycle failure stops the host.

| kind | purpose | answer |
|---|---|---|
| `message` | Add user text and attachments to a Session, creating a root Session when the selector is new. | `accepted` |
| `answer` | Answer a permission prompt. | `accepted` |
| `control` | Change a Session; see [Controls](#controls). | `accepted` |
| `sessions` | List Sessions, filtered and paged. | `sessions` |
| `rename` | Change a Session's display title. | `renamed` |
| `history` | Read conversation pages, record text, content bytes, or an input draft. | `history` |
| `settings` | Read or edit saved defaults, or inspect capabilities. | `settings` |
| `quit_agent` | Stop the host and all its Sessions. | `quitting` |

### Messages

A message has `text`, optional `attachments` (local file paths the host copies into the Session, such as images), and a target.
File references stay in the text as `@path`; the agent reads them with its own tools and permissions.
A new root Session needs `session` (a selector) and an absolute existing `workdir`, with optional `model` and `reasoning_effort` overrides; an existing Session keeps its settings.
`context_only` messages carry a local shell `capture` and add context without waking the model.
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
| `bind` | `session`, optional `model`, `reasoning_effort` (null clears), `workdir`, `tools`, `permission_mode` | Change settings for the next model step; a new permission mode applies to the next permission decision. `tools` must be activated tools. |

```json
{"kind":"control","id":"rewind-1","control":"rewind","session":"main","before_input":"entry_..."}
{"kind":"control","id":"fork-1","control":"fork","session":"main","selector":"alternative","before_input":"entry_..."}
```

The `input_draft` history view returns a user input's text, so a client can restore the draft after a rewind is accepted.
Requests that need the Session to run in this host are refused for a Session another host runs.

### Permission prompts and questions

A Session waiting for the user carries `question`. For an `ask_user` call, `text` and `options` are the model's question and choices, and any nonempty answer settles it.
A Session waiting for permission carries `question` with `id`, the full `text` (tool, command or path, and working directory), and `options` `Deny`, `Approve once`, and, when the call can be saved as a rule, `Always allow`; the text then names the rules it would add.
The question is the oldest open prompt; later prompts follow when it resolves.
An `answer` request has `session_id`, `question_id`, and `text`; `Approve once` starts the task; `Always allow` saves the rules in the user configuration and starts it; any other answer denies it. Ordinary messages do not answer prompts.

```json
{"kind":"answer","id":"a1","session_id":"main","question_id":"task_...","text":"Approve once"}
```

## Notifications

| kind | meaning |
|---|---|
| `host` | Host instance, launch mode (`standalone` for a headless script host, `shared` for a host that clients attach to), and `protocol_version` 9. Sent first; clients reject other versions. |
| `session` | A Session snapshot (below). |
| `message` | A stored message in `message` (below): input, an assistant turn, a tool result, a compaction summary, or a notice. |
| `task` | A task changed state; the task is in `task` (below). |
| `delta` | Provisional text or visible reasoning of the step that follows message `after`. |
| `accepted` | Input or a control committed: `session`, `input` (the history entry), and `sequence`. |
| `problem` | A correlated refusal or failure, or an uncorrelated host problem, with a stable `code` (below). |
| `quitting` | Shutdown was requested; cleanup can still be running. |
| `sessions`, `renamed`, `history`, `settings` | Query results. |

Every `problem` carries `code`; clients branch on it and show `text` to people.

| code | meaning |
|---|---|
| `invalid_request` | The request could not be decoded or failed validation. |
| `refused` | The host declined it because of current state, ownership, or a rule. |
| `too_large` | A request or reply exceeds a size limit. |
| `unavailable` | The host is stopping, the request did not arrive in time, or a model retry is pending. |
| `internal` | An unexpected host fault; the host keeps serving other requests. |

[`protocol.schema.json`](../src/Galatea.App/Protocol/protocol.schema.json) is the machine-readable contract: a JSON Schema of every request and notification shape, generated from the protocol's wire records. A test fails when it no longer matches the code; regenerate it with `GALATEA_UPDATE_SCHEMA=1` after reviewing the change.
The protocol version must match exactly, and both sides refuse unknown members.

Host messages omit absent members and never contain `null`; a member the host always writes is required.
Requests accept `null` only where documented: settings edits and `bind` `reasoning_effort`.

### Session snapshots

| member | meaning |
|---|---|
| `session`, `selector`, `title`, `parent` | Identity, the name clients address, display title, and parent Session. |
| `state` | `idle`, `running`, `waiting` (a permission prompt is open), or `closed`. |
| `binding` | Model, reasoning effort, working directory, selected tools, and `permission_mode` (`default`, `acceptEdits`, `plan`, `auto`, or `bypass`). |
| `question` | The open permission prompt, when any. |
| `root`, `budget_limit`, `tokens_charged` | The root Session, which owns the budget, the budget, and recorded spend. A root's spend includes its children; a child's remaining budget is its root's limit less its root's spend. |
| `head` | The newest message on the active path, absent before the first message. |
| `context` | Estimated input tokens and the context window. |
| `owner_host` | Another live host that runs this Session; absent when this host runs it or nobody does. |
| `instance` | The publishing host. |

Session list entries add `activity` text, a `priority` (0 needs attention, 1 runs, 2 rests), and `last_activity`.
List replies reject duplicate Session IDs and parent cycles before updating client state.

### Messages and tasks

| member | meaning |
|---|---|
| `id`, `session`, `parent`, `sequence`, `at_ms` | Identity, Session, the previous message on its path, store order, and time. |
| `queued` | Input accepted during a step; it joins the path at the step's end. |
| `kind` | `input`, `assistant`, `result`, `summary`, or `notice`. Members that do not apply to the kind are absent. |
| `source` | Who produced input: `user`, `agent:<session>`, `task:<task>`, or `harness:<name>`. |
| `parts`, `part_count` | Text, saved-output references, and media, up to 32 parts. |
| `reasoning`, `tool_calls`, `model` | An assistant turn's visible reasoning, its tool calls (`id`, `name`, `arguments`, and the `subject` its tool names), and its model. |
| `call_id`, `outcome`, `task` | A result's call, and either its finished outcome (`kind`: `returned`, `failed`, `denied`, `cancelled`, or `unknown`; `text`; `parts`; `complete`, false when `text` was cut) or the task it started. |
| `text` | A summary's or notice's text. |
| `complete` | False when a text member was cut at the record limit; `record_text` reads the full text. |

A task has `id`, `session`, `call_id`, `name`, `arguments`, `state` (`pending`, `waiting` for a permission answer, `running`, or `done` with an `outcome`), `output` (its output file in the Session directory), start and finish times, and `summary`.
A summary has `action` (a short verb phrase) and optional `subject`, `outcome`, and `detail`. The host derives it from the tool's arguments and result; clients show it as text and never parse it.
A permission prompt's `question.id` names the call it gates: the issuing assistant message ID and the call ID joined by `/`.

## History

`history` requires `session_id` and a `view`: `conversation`, `record_text`, `content_bytes`, or `input_draft`; each view accepts only its own members. History reads never start model execution.
A conversation reply carries messages of the active path, oldest first, and the tasks they refer to. A query takes an exclusive `after` and an optional inclusive `through` store position; its cursor continues toward older messages and binds the position it was read at. A search matches message text and keeps the turn that issued a matching result; a record filter selects one message, or a turn and the results of one call.
`record_text` reads one field by record: a message ID, or a call key (message ID and call ID joined by `/`) for a call's arguments or result. Saved outputs and media are read by file in bounded byte ranges; clients combine bytes before decoding characters that cross a range boundary. Partial text never counts as complete.

The protocol has no file-browsing operations. A client runs on the same machine as its host and completes `@path` references by listing the working directory itself.

## Settings

A settings read returns saved defaults, effective settings, optional project defaults for a `workdir`, and the saved configuration version.
An edit names that version; omitted fields stay unchanged and `null` removes a saved value. The complete candidate is validated before an atomic replacement. Saved defaults apply after a restart.
Capability inspection lists configured and available tools with names, descriptions, sources, and failure reasons. It never invokes a tool or a model and never exposes credentials.

## Local access

All connected clients act for the same user and can inspect every Session in the store. Session IDs route requests; they are not user identities.
Attached clients authenticate with the access key from the host's private registry record; in-process clients need no transport credential.
Request bodies must arrive within 10 seconds; transports and script decoders bound bodies and lines before reading them.
