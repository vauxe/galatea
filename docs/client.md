# Client protocol

This document defines the wire messages exchanged between Galatea's host and its clients. See [Architecture](../ARCHITECTURE.md#clients) for client roles and [Configuration](configuration.md#shared-host-connections) for socket paths and limits.

## Access modes

| mode | transport |
|---|---|
| in-process client | Typed request and notification values passed directly |
| script stdin/stdout | Plain text lines or JSONL requests in, JSONL notifications out |
| attached client | UTF-8 NDJSON over the user-private `host.sock` Unix socket |

Plain-text script mode subscribes to its generated root selector before sending the first message; structured JSONL scripts send `subscribe` explicitly for live detail streams. Multiple clients can attach to the same Session at once: the host serializes accepted commits while each client owns its local drafts, selection, and scroll position.

## Synchronization

The wire protocol carries the agent core's records—Session snapshots, stored messages, and tasks—and clients derive their presentation from them.

On connect, the host sends `host` metadata, then a `session` snapshot for each open Session and any `startup_notice` notifications, before registering the connection for live broadcasts. Connection succeeds once the first nonblank line decodes as `host`.

Every connection starts unsubscribed and can subscribe to one Session at a time. Only subscribed connections receive stored `message` records, `task` updates, and provisional `delta` text for that Session. Archived Sessions can be queried via the paged `sessions` request with `include_ended`.

- **Broadcasts**: `host`, `startup_notice`, `quitting`, and live `session` snapshots go to all connected clients. Receipts and query replies go only to the requester.
- **Message order and repair**: Messages form a `parent`-linked tree (`sequence` tracks arrival order because queued inputs keep their arrival sequence until attached). When a snapshot's `head` names a message the client has not seen, the client pages `history` forward from its newest held record to fill gaps after reconnect.
- **Rewinds**: When `head` moves back to an earlier held record followed by another held record, the Session rewound: the client reloads the kept prefix, drops provisional deltas, and keeps local drafts.
- **Deltas and slow clients**: A `delta` is provisional text for the step following message `after`; the stored assistant message replaces it without duplication, and missed deltas are not replayed. Slow clients that exceed their output queue or write timeout are disconnected.

## Requests

Every request JSON object requires `kind` and a nonempty `id`. Unknown, duplicate, or mistyped fields are refused with a correlated `problem`. Every request receives either its typed result or a correlated `problem`.

| `kind` | purpose | reply |
|---|---|---|
| `subscribe` | Follow one Session's live detail stream, or unsubscribe (`null`/omitted) | `subscribed` |
| `host_status` | Read live host metrics, open Sessions, and unfinished tasks | `host_status` |
| `delete_session` | Delete a Session and all descendants | `deleted` |
| `message` | Append user text and attachments (creating a root Session for a new selector) | `accepted` |
| `answer` | Answer an open permission prompt or `ask_user` question | `accepted` |
| `control` | Change or control a Session (see [Controls](#controls)) | `accepted` |
| `sessions` | List Sessions with optional filters and pagination | `sessions` |
| `rename` | Change a Session's display title | `renamed` |
| `history` | Read conversation pages, retained text slices, or a user input draft | `history` |
| `settings` | Read or update backend configuration, or inspect available tools | `settings` or `capabilities` |
| `quit_agent` | Shut down the host and all its Sessions | `quitting` |

### Subscriptions

Pass `session_id` as a canonical Session ID or root selector (which resolves deterministically even before the first message creates the Session), or omit/`null` it to unsubscribe. The `subscribed` reply carries the canonical `session_id` when set, and takes effect before the next request on that connection runs.

```json
{"kind":"subscribe","id":"s1","session_id":"main"}
{"kind":"subscribe","id":"s2","session_id":null}
```

### Host status and deletion

`host_status` takes only `id` and returns a `status` object containing:

- **Host info**: `instance`, `pid`, `uptime_ms`, connected client count, byte sizes for database, WAL, and Session files, and running/pending/configured leaf task slots.
- **Open Sessions**: canonical ID, selector, parent, title, working directory, model, run state, `stepping` flag, turn step count, consecutive tool failures, token spend, optional budget, `last_activity` (Unix ms), and any unfinished tasks (`id`, `name`, `state`, and `elapsed_ms` once started). Absent optional fields are omitted.

`delete_session` takes `session_id` (canonical ID or root selector) and optional `force` (default `false`). Open or active subtrees are refused unless `force` is `true`. The `deleted` reply carries the canonical `session_id` and `deleted_count` (target plus descendants).

```json
{"kind":"host_status","id":"status-1"}
{"kind":"delete_session","id":"delete-1","session_id":"main","force":true}
```

### Messages

A `message` request carries `text`, optional `attachments` (local paths copied into the Session, such as images), optional `context_only` (records local shell output without waking the model), and a target via either `session` (selector) or `session_id` (canonical ID). File references stay inline as `@path` text for the agent's own tools.

- Creating a new root Session requires `session` and an absolute existing `workdir`.
- A new selector accepts optional `provider`, `model`, `reasoning_effort`, and `instructions`. Provider names refer to the host's configured definitions. Instructions must be strict UTF-8 and fit in 64 KiB. The Session stores the complete text in its [system prompt prefix](configuration.md#user-and-workspace-instructions).
- Use only the identifier when targeting an existing Session by `session_id`. An existing selector accepts `workdir` for redelivery compatibility. Provider, model, effort, and instructions on a selector require creation unless the host has already accepted that exact request.

The host commits before sending `accepted`. Reusing `id` with the same payload returns the original receipt; reusing `id` with a different payload is refused. Input sent during an active model step queues until the step ends without interrupting it.

```json
{"kind":"message","id":"m1","session":"main","text":"Run the tests.","workdir":"/work/project"}
```

### Controls

| `control` | fields | effect |
|---|---|---|
| `cancel` | `session` | Interrupt the active model step; background tasks continue. |
| `close` | `session` | Close the Session and descendants, stop their work, and refuse new input. |
| `compact` | `session` | Request a full compaction summary (refused while a step is running). |
| `rewind` | `session`, `before_input` | Move `head` before the named user input message ID; later turns leave the active path. |
| `fork` | `session`, `selector`, optional `before_input` | Create a new Session from the active path (optionally ending before `before_input`). |
| `budget` | `session`, `tokens` | Set token budget (`0` clears it). |
| `bind` | `session`, optional `provider`, `model`, `reasoning_effort` (`null` clears), `workdir`, `tools`, `permission_mode` | Update Session settings for the next step or permission check. |

```json
{"kind":"control","id":"rewind-1","control":"rewind","session":"main","before_input":"0123456789abcdef0123456789abcdef"}
{"kind":"control","id":"fork-1","control":"fork","session":"main","selector":"alternative","before_input":"0123456789abcdef0123456789abcdef"}
```

Use the `input_draft` history view to fetch a rewound user input's text for restoring into the composer.

### Permission prompts and questions

A Session in `waiting` state exposes the oldest open prompt in `question` (`id`, `text`, `options`):

- **`ask_user` questions**: Carry the model's `text` and `options`; any nonempty answer settles the question.
- **Permission prompts**: Show the tool name, reviewed working directory, and arguments (up to 32,768 UTF-8 bytes), with choices `Deny`, `Approve once`, and (when rule generation applies) `Always allow`. Changing `workdir` via `bind` is refused while a permission prompt is open.

`answer` takes `session_id`, `question_id`, and `text`. For permission prompts, `Approve once` or `yes` approves once, `Always allow` atomically saves suggested rules to `config.json` before approving (both require the working directory to match the reviewed directory), and `Deny` or `no` denies. Invalid replies are refused without closing the prompt.

```json
{"kind":"answer","id":"a1","session_id":"main","question_id":"<messageId>/<callId>","text":"Approve once"}
```

## Notifications

| `kind` | meaning |
|---|---|
| `host` | First message: `host` object with `instance` and tagged `mode` (`standalone` or `shared`). |
| `session` | Session state update in `snapshot`. |
| `startup_notice` | Host startup diagnostic with `instance`, `index`, and `text`. |
| `message` | Stored message record in `message`. |
| `task` | Task state change in `task`. |
| `delta` | Provisional `text` for the step following message `after`; `reasoning` flags visible reasoning. |
| `accepted` | Committed input, control, or answer: `id` (request ID), `session`, `input` (message ID for `message`, `"control-" + id` for `control`, or `question_id` for `answer`), and `sequence`. |
| `problem` | Refusal, error, or host diagnostic with `code`, `text`, and optional request `id`. |
| `quitting` | Host shutdown started (carries requester's `id`; cleanup may still be finishing). |
| `subscribed` | Reply to `subscribe`: `id` and optional canonical `session_id`. |
| `host_status` | Reply to `host_status`: `id` and `status`. |
| `deleted` | Reply to `delete_session`: `id`, canonical `session_id`, and `deleted_count`. |
| `sessions`, `history`, `settings`, `capabilities` | Query replies with `id` and typed `items`. |
| `renamed` | Reply to `rename`: `id` and `session`. |

Problem codes (`problem.code`):

| `code` | meaning |
|---|---|
| `invalid_request` | Request failed decoding, validation, or incoming socket frame size limits. |
| `refused` | Declined due to current state or a policy rule. |
| `too_large` | An outgoing client request or host notification exceeded its frame size limit. |
| `unavailable` | Host is stopping, request timed out, or a provider retry is pending. |
| `internal` | Unexpected host error; other requests continue normally. |

[`protocol.schema.json`](../src/Galatea.App/Protocol/protocol.schema.json) is the generated JSON Schema for every request and notification. A test fails when it drifts; regenerate it with `GALATEA_UPDATE_SCHEMA=1`. Both ends decode strictly and reject unknown fields. Host payloads omit absent members and never emit `null`; requests accept `null` only where documented.

### Session snapshots

| field | meaning |
|---|---|
| `session`, `selector`, `title`, `parent`, `preview` | Canonical ID, client selector, display title, optional parent ID, and first user message excerpt (capped at 256 bytes). |
| `state` | `idle`, `running`, `waiting` (open prompt), or `closed`. |
| `stepping` | Whether a model step is currently active (`state` can still be `running` for background tasks alone). |
| `binding` | Optional provider name, model, reasoning effort, working directory, selected tools, and `permission_mode` (`auto`, `ask`, or `bypass`). |
| `question` | Oldest open permission prompt or `ask_user` question, if any. |
| `root`, `budget_limit`, `tokens_charged` | Root Session ID (budget owner), optional limit, and recorded spend (root spend includes descendants). |
| `head` | Newest message ID on the active path (omitted before the first message). |
| `context` | `window_tokens` (`contextWindow - reservedOutput`) and optional `estimated_tokens` (included on live snapshots and single-Session queries, omitted on handshake and list pages). |
| `instance` | Publishing host instance ID. |

A parked turn reports `state: waiting` with its open question and no active model step. A prompt uses a waiting task snapshot. After settlement, the host publishes the matched result for the original call. A background reply carries a live task handle and is followed by its task notification.

Each `sessions` list item pairs `snapshot` with `activity`, `priority` (`0` attention, `1` running, `2` idle), and `last_activity`.

### Messages and tasks

Stored messages have `id`, `session`, `parent`, `sequence`, and a tagged `body`:

| `body` kind | fields |
|---|---|
| `input` | `source` (`user`, `agent` with `session`, `task` with `task`, or `harness` with `name`), `content`, and `queued`. |
| `assistant` | `content`, optional `reasoning`, and `tool_calls` (`id`, `name`, `arguments`, `arguments_complete`, optional `subject`). |
| `result` | `call_id` and tagged `reply` (`finished` with `outcome`, or `started` with `task` ID). |
| `summary`, `notice` | `content` with `text` and `complete`. |

Input and assistant `content` carry up to 32 `parts`, `part_count`, and `complete` (when `false`, read full text via `record_text`). Parts are tagged objects: `text` (`text`), `image` (`reference`, `media_type`), or `saved` (`reference`, `preview`), with `byte_length` on file references when available.

A `task` carries `id`, `session`, `call_id`, `name`, `arguments`, `state` (`pending`, `waiting`, `running`, or `done` with `outcome` containing `kind`, `text`, `complete`), optional `started_at_ms`, and `summary`. `summary` has `action` (the raw tool name) plus optional `subject` and `outcome` derived by the host for generic display. Prompt `question.id` is `<assistantMessageId>/<callId>` (or fallback `task/<taskId>`).

## History

`history` requires `session_id` and a `view`, returning a tagged `items` object (`page`, `slice`, or `draft`) without starting model work:

- **`conversation`**: Returns messages along the active path (oldest first) plus their referenced tasks. Supports an exclusive `after` store position for gap repair, a backward `cursor` anchored to the first page's history position (invalidated if a rewind modifies the path after that position), and text search (which keeps the issuing turn of any matching result).
- **`record_text`**: Reads UTF-8 byte ranges of one field on a message (`record` = message ID) or tool call (`record` = `<messageId>/<callId>`). `field` defaults to `text`, or accepts `reasoning`, `arguments`, or `part:<index>` (also covering saved text parts). Slices align to UTF-8 character boundaries, where `text` byte length equals `range_end - range_start` and `complete` is true when `range_end` reaches `total_bytes`.
- **`input_draft`**: Returns a stored user input's text (used to restore a rewound prompt into the composer).

The protocol has no file-browsing endpoints; local clients complete `@path` directly against the working directory.

## Settings

Send `{"kind":"settings","id":"read","operation":"get"}` to retrieve a snapshot. The reply carries the following fields in `items`.

| field | value |
|---|---|
| `config` | The complete validated [backend configuration](configuration.md#backend-configuration). Unset sections and fields are omitted. |
| `version` | An opaque content version of the saved file. Pass this value back as `expected_version`. |
| `saved` | Resolved default model and provider details when a default is configured. Credentials appear as reference names or paths. |
| `project` | Resolved model and provider defaults for the optional `workdir`. |
| `provider_models` | Available model suggestions by configured provider name. Clients can also accept a model ID from the user. |
| `model_choices`, `reasoning_choices` | Available suggestions across the configuration. |
| `restart_required` | `true` if the saved MCP mounts differ from the startup mounts. |

An update replaces each supplied top-level section in one transaction from the client's perspective. Omitted sections retain their saved values. A `null` section removes it and restores its default. Send dependent changes together, for example when introducing a provider and selecting it.

```json
{"kind":"settings","id":"write","operation":"update","expected_version":"<version>","values":{"providers":{"local":{"kind":"openai-compat","base_url":"http://localhost:8000/v1","key_env":"LOCAL_API_KEY"}},"model":{"provider":"local","model":"main"},"classifier_model":null}}
```

The host refuses stale versions and validates the entire candidate with the same rules as a file load. A successful update atomically replaces the file and returns the resulting snapshot. Settings replies are bounded by the client protocol line limit. Providers and model defaults apply to new Sessions and explicit provider binds. Existing Sessions keep their main bindings and modes. Classifier, permission rules, shell environment, and hooks apply to later operations. MCP changes apply after the host restarts.

Capability queries list selectable tools (`name`, `description` capped at 1,024 UTF-8 bytes, `source`, and `selected`) without invoking tools, models, or credentials.

## Local access

Every connected client acts as the host user and can inspect all Sessions in the store. OS permissions protect the `0700` data directory and `0600` socket; in-process clients pass typed values directly.

Socket lines are capped at 1 MiB before decoding and blank lines are ignored. Malformed requests return a correlated `problem` when an `id` can be decoded; invalid UTF-8 or oversized incoming lines return `invalid_request` (when applicable) and close the connection. Ordinary requests execute in order per connection; `quit_agent` can interrupt pending work and emits `quitting` before closing.

## Wire codec flow

`Galatea.Protocol` (`src/Galatea.App/Protocol/`) defines the shared `Request` and `Notification` types and codecs without referencing `Galatea.Agent` domain or storage types:

```text
Client Request      -> ClientProtocol.encode -> JSON line -> Protocol.decode -> backend handler
Client Notification <- ClientProtocol.decode <- JSON line <- Protocol.encode <- backend
```

Transports use `BoundedLineReader` (`src/Galatea.App/Common/BoundedIO.fs`) for bounded UTF-8 framing; App validates domain preconditions after decoding.
