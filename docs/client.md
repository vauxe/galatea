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

On connection the host sends `host` metadata, then a `session` snapshot for every Session.
Snapshot notifications and Session queries share one validation.
Each snapshot carries `history_position` (the latest committed message position) and `path_position` (changes when rewind or fork replaces the active path).
A client reads history through the snapshot's position. Entry identities and positions keep duplicate or older content from replacing newer content.
When `path_position` changes, the client invalidates pending history reads, reloads the conversation, keeps local drafts, and drops provisional output.

Live notifications go to every connected client; receipts and query results go only to the requester.
Deltas are provisional and can be lost on disconnection; the stored reply replaces them without duplication.
On reconnect or a detected gap, the client refreshes snapshots and reads the missing history. A slow client is disconnected rather than blocking work.
`active_calls` restores running calls whose records are not yet readable. An older notification cannot restore a call absent from a newer snapshot.
Call snapshots carry the string `target` and `target_kind` (`model`, `compaction`, or `tool`); clients never infer the kind from the name.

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
| `workspace` | Browse, search, preview, inspect Git, create a directory, or capture a file. | `workspace` |
| `settings` | Read or edit saved defaults, or inspect capabilities. | `settings` |
| `quit_agent` | Stop the host and all its Sessions. | `quitting` |

### Messages

A message has `text`, optional `attachments` (paths) and `captures` (capture tokens), and a target.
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

The `input_draft` history view returns a user input's text and re-captured attachments, so a client can restore the draft after a rewind is accepted.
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
| `host` | Host instance, launch mode (`standalone` or `shared`), and `protocol_version` 7. Sent first; clients reject other versions. |
| `session` | A Session snapshot (below). |
| `call` | A model, compaction, or tool call changed state. |
| `delta` | Provisional text or visible reasoning for a turn. |
| `reply` | Completed assistant text was recorded. |
| `control` | A control or harness notice was recorded. |
| `accepted` | Input or a control committed: `session`, `input` (the history entry), and `sequence`. |
| `problem` | A correlated refusal or failure, or an uncorrelated host problem, with a stable `code` (below). |
| `quitting` | Shutdown was requested; cleanup can still be running. |
| `sessions`, `renamed`, `history`, `workspace`, `settings` | Query results. |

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
| `budget_owner`, `budget_limit`, `balance`, `tokens_charged` | The root that owns the budget, the limit, the remaining tokens, and recorded spend. A root's spend includes its children. |
| `active_calls`, `blocked_calls`, `running_calls` | Running and waiting calls. |
| `history_position`, `path_position` | Synchronization positions. |
| `context` | Estimated input tokens and the context window. |
| `owner_host` | Another live host that runs this Session; absent when this host runs it or nobody does. |
| `instance`, `revision` | The publishing host and a per-host revision for ordering snapshots. |

Session list entries add `activity` text, a `priority` (0 needs attention, 1 runs, 2 rests), and `last_activity`.
List replies reject duplicate Session IDs and parent cycles before updating client state.

Tool calls and tool items carry `summary`: `action` (a short verb phrase) and optional `subject`, `outcome`, and `detail`.
The host derives it from the tool's arguments and result; clients show it as text and never parse it.

## History and workspace

`history` requires `session_id` and a `view`: `conversation`, `record_text`, `content_bytes`, or `input_draft`; each view accepts only its own members. History reads never start model execution.
A conversation query takes an exclusive `after` and an inclusive `through` position; its cursor binds both and the query. The reply repeats the snapshot positions, and a mismatch fails the read.
A history item's `record` locates stored data and its `id` identifies a displayed entry. Tool items carry an optional `tool` name; clients never select tool-specific parsing from it.
Saved results are read by record and part, in bounded byte ranges; clients combine bytes before decoding characters that cross a range boundary. Partial previews never count as complete text.
Compaction summaries have item kind `summary`.

`workspace` operations act in the selected Session's working directory or an absolute draft directory, within `tools.local.root` and its exclusions. They grant no file access to the agent.
Preview selects a line or byte offset, never both; capture selects a file range or supplied text, never both.
A capture stores the observed bytes in the Session and returns a token bound to that Session and directory; the message that uses the token does not reread the path.
Replies carry their `operation`, which must match the pending request. Reading several files is not an atomic snapshot.

## Settings

A settings read returns saved defaults, effective settings, optional project defaults for a `workdir`, and the saved configuration version.
An edit names that version; omitted fields stay unchanged and `null` removes a saved value. The complete candidate is validated before an atomic replacement. Saved defaults apply after a restart.
Capability inspection lists configured and available tools with names, descriptions, sources, and failure reasons. It never invokes a tool or a model and never exposes credentials.

## Local access

All connected clients act for the same user and can inspect every Session in the store. Session IDs route requests; they are not user identities.
Attached clients authenticate with the access key from the host's private registry record; in-process clients need no transport credential.
Request bodies must arrive within 10 seconds; transports and script decoders bound bodies and lines before reading them.
