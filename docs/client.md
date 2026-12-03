# Client protocol

This document defines the wire messages exchanged between Galatea's host and its clients. See [Architecture](../ARCHITECTURE.md#clients) for client roles and [Configuration](configuration.md#shared-host-connections) for socket paths and limits.

## Access modes

| mode | transport |
|---|---|
| in-process client | Typed request and notification values passed directly |
| attached client | UTF-8 NDJSON over the user-private `host.sock` Unix socket |

The terminal client and [print mode](configuration.md#one-shot-execution) connect to the shared host socket. Multiple clients can attach to the same Session at once: the host serializes accepted commits while each client owns its local drafts, selection, and scroll position.

## Synchronization

The wire protocol carries the agent core's records—Session snapshots, stored messages, and tasks—and clients derive their presentation from them.

On connect, the host sends `host` metadata, then a `session` snapshot for each open Session and any `startup_notice` notifications, before registering the connection for live broadcasts. Connection succeeds once the first nonblank line decodes as `host`.

Every connection starts unsubscribed and can subscribe to one Session at a time. Only subscribed connections receive stored `message` records, `task` updates, provisional `delta` text, and `turn_finished` boundaries for that Session. Archived Sessions can be queried via the paged `sessions` request with `include_ended`.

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
| `btw` | Ask an ephemeral side question against an idle Session's context | `btw` |
| `answer` | Answer an open permission prompt or `ask_user` question | `accepted` |
| `control` | Change or control a Session (see [Controls](#controls)) | `accepted` |
| `sessions` | List Sessions with optional filters and pagination | `sessions` |
| `rename` | Change a Session's display title | `renamed` |
| `history` | Read conversation pages, retained text, a user input draft, a context breakdown, or a redacted request preview | `history` |
| `settings` | Read or update backend configuration, reload tools, or inspect available tools | `settings` or `capabilities` |
| `profile` | List, read, save, or delete root Session templates | `profile` |
| `channel` | Manage members, post, trigger, read, or subscribe to a channel | `channel` |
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
- **Open Sessions**: canonical ID, selector, parent, title, working directory, model, run state, `stepping` flag, turn step count, consecutive tool failures, token spend, optional budget, `last_activity` (Unix ms), and any unfinished tasks (`task_id`, `name`, `state`, and `elapsed_ms` once started). Task state is `pending`, `running`, `waiting_for_permission`, or `waiting_for_answer`. Absent optional fields are omitted.

`delete_session` takes `session_id` (canonical ID or root selector) and optional `force` (default `false`). The host returns `active_subtree` when an open or active subtree requires `force: true`. It returns `not_found` when the target is missing and `unavailable` when the subtree is still stopping. The `deleted` reply carries the canonical `session_id` and `deleted_count` (target plus descendants).

```json
{"kind":"host_status","id":"status-1"}
{"kind":"delete_session","id":"delete-1","session_id":"main","force":true}
```

### Messages

A `message` request carries `text`, optional `attachments` (local paths copied into the Session, such as images), optional `context_only` (records local shell output without waking the model), and a target via either `session` (selector) or `session_id` (canonical ID). The terminal stages clipboard bitmaps and copied image files before sending their temporary paths as attachments. The host stores supported images as native image parts. File references stay inline as `@path` text for the agent's own tools.

An attachment can supply the entire message with `text: ""`. Attachment paths resolve in the Session working directory. The host recognizes supported image signatures, prepares the image for model input, and stores it under the Session's `files/` directory. The committed history includes an image part with its stored reference and media type. Clients must keep the original paths readable until they receive `accepted`. Channel posts accept text only.

One message accepts up to 32 attachment paths and 64 MiB of attachment data in total. An individual image can use up to 20 MiB of that budget.

- Creating a new root Session requires `session` and an absolute existing `workdir`. The host validates text size, workdir, and attachments before creating or publishing a new root Session, rolling back newly created rows and staged attachment files if admission or file writing fails so the selector can be retried cleanly.
- A new root message may include `max_budget`, a positive integer token limit applied before the first model step.
- A new selector accepts optional `profile`, `raw_prompt`, `provider`, `model`, `reasoning_effort`, `permission_mode`, `tools`, and `instructions`. An explicit null for `reasoning_effort` clears inherited effort when creating a Session. Explicit settings override [profile defaults](configuration.md#profiles). Provider names refer to the host's configured definitions. An empty tool list offers no tools. Instructions must be strict UTF-8 and fit in 64 KiB.
- The Session stores the selected text for its [system prompt prefix](configuration.md#user-and-workspace-instructions). A true `raw_prompt` uses that text as the complete system prompt. With a profile and a false `raw_prompt`, the selected text replaces the default persona and the host includes its tool and workspace guidance.
- An existing Session accepts optional `require_idle: true` to atomically refuse admission while the Session is busy, queued, or waiting, plus optional `idle_overrides` (`binding` and/or `max_budget`, valid only with `require_idle: true`) committed in the same transaction as the accepted input and left untouched on refusal. Non-`context_only` `require_idle` inputs attach directly and run in an isolated turn until the host publishes a matching `turn_finished` notification, deferring ordinary queued inputs until that turn completes. An existing selector also accepts `workdir` for redelivery compatibility; other creation fields require a new selector or exact redelivery.

The host commits before sending `accepted`. Reusing `id` with the same payload returns the original receipt; reusing `id` with a different payload is refused. Input sent during an active model step queues until the step ends without interrupting it (capped at 64 pending client-submitted queued inputs per Session, checked after idempotency redelivery).

```json
{"kind":"message","id":"m1","session":"main","text":"Run the tests.","workdir":"/work/project"}
```

### Controls

| `control` | fields | effect |
|---|---|---|
| `cancel` | `session`, optional `input` | Interrupt the active model step; background tasks continue. When `input` names an admitted receipt, the host cancels only that isolated turn (returning idempotent `accepted` without disturbing later turns if it already finished) and lets deferred queued inputs hand off normally. |
| `close` | `session` | Close the Session and descendants, stop their work, and refuse new input. |
| `compact` | `session`, optional `focus` (up to 4 KiB UTF-8) | Request a full compaction summary, optionally steered by `focus`. The host refuses it while a step is running or a turn is suspended. |
| `rewind` | `session`, `before_input` | Move `head` to the parent of the named user input on the active path. |
| `fork` | `session`, `selector`, optional `before_input` | Create a new Session from the active path (optionally ending before `before_input`). A tool call with no recorded result at the fork point gets an `Unknown` result in the copy. Its task stays in the source Session. |
| `budget` | `session`, `tokens` | Set token budget (`0` clears it). |
| `bind` | `session`, optional `provider`, `model`, `reasoning_effort` (`null` clears), `workdir`, `tools`, `permission_mode` | Update Session settings for the next step or permission check. The host refuses `workdir` changes while a turn is suspended. |

A successful rewind returns the standard `accepted` receipt. Rewind applies to the conversation and its tasks. See [Controls and deletion](agent.md#controls-and-deletion) for task and child Session handling.

An open permission prompt or `ask_user` question keeps the turn suspended. Both restrictions apply until the waiting turn finishes.

```json
{"kind":"control","id":"rewind-1","control":"rewind","session":"main","before_input":"0123456789abcdef0123456789abcdef"}
{"kind":"control","id":"fork-1","control":"fork","session":"main","selector":"alternative","before_input":"0123456789abcdef0123456789abcdef"}
```

Use the `input_draft` history view to fetch a rewound user input's text for restoring into the composer.

### Side questions

`btw` takes a canonical `session_id` (nonblank up to 256 UTF-8 bytes) and `question` (nonblank up to 32 KiB UTF-8). The host admits it only for an open, idle Session with no suspended turn, unfinished tasks, or queued work, and dispatches the model call without blocking subsequent requests (such as `control` `cancel`) on the same connection. The correlated `btw` reply carries `id`, `session`, and `answer` to the requesting client only, leaving the message tree and `ContextView` unchanged while recording reported token spend. See [Ephemeral side questions](agent.md#ephemeral-side-questions).

### Permission prompts and questions

A Session in `waiting` state exposes the oldest open prompt in `question` (`id`, `kind`, `text`, and `options`). Clients use `kind` to distinguish the two cases.

- A **`prompt`** from `ask_user` carries the model's `text` and `options`. Any nonempty answer settles the question.
- An **`approval`** shows the tool name, reviewed working directory, and arguments, with the text capped at 32,768 UTF-8 bytes. It offers `Deny`, `Approve once`, and `Always allow` when rule generation applies.

`answer` takes `session_id`, `question_id`, and `text`. For permission prompts, `Approve once` or `yes` approves once, `Always allow` atomically saves suggested rules to `config.json` before approving (both require the working directory to match the reviewed directory), and `Deny` or `no` denies. Invalid replies are refused without closing the prompt.

```json
{"kind":"answer","id":"a1","session_id":"main","question_id":"<messageId>/<callId>","text":"Approve once"}
```

## Profiles

Send `kind: "profile"` with an `operation` and `id`. The reply carries the same `id` and an `items` object with its own `kind`.

| `operation` | fields | reply `items.kind` and fields |
|---|---|---|
| `list` | | `listed` with `names` |
| `get` | `name` | `found` with `profile` |
| `save` | `profile` | `saved` with `profile` |
| `delete` | `name` | `deleted` with `name` |

A profile object requires `name` and `system_prompt`. Optional fields are boolean `raw_prompt`, `display_name`, `provider`, `model`, `reasoning_effort`, `permission_mode`, and the `tools` list. Save validates the full object before replacing the profile. Profile names use lowercase ASCII identifiers. The prompt accepts up to 64 KiB of UTF-8. Display and model identifiers must be nonblank and at most 256 UTF-8 bytes. Tool names use the same limit and must be unique within the list of up to 4,096 entries. See [Profiles](configuration.md#profiles) for filename rules and file limits.

```json
{"kind":"profile","id":"p1","operation":"save","profile":{"name":"reviewer","system_prompt":"Review the evidence.","raw_prompt":false,"tools":["read"]}}
```

## Rooms

Send `kind: "room"` with an `operation` and `id`. The reply carries the same `id` and an `items` object with its own `kind`. Operations on one room use the canonical `room_id` returned at creation.

| `operation` | additional fields | reply `items.kind` and fields |
|---|---|---|
| `list` | | `listed` with compact `rooms` (`RoomSummary` entries, capped at 128 retained rooms) |
| `create` | `title`, `mode` (`mention` or `banter`), and `members` | `saved` with `snapshot` |
| `edit` | `room_id` and `changes` (`title`, `mode`, `archived`, `additions`, `members` remove/mute edits) | `saved` with `snapshot` |
| `delete` | `room_id` | `deleted` with `room_id` |
| `post` | `room_id`, `content`, `delivery` (`auto` or `note_only`) | `posted` with `message` |
| `continue` | `room_id` (valid in `banter` mode when idle) | `continued` with `room_id` |
| `history` | `room_id` and optional exclusive `after` sequence | `history` with `page` (`room_id`, up to 8 `messages`, optional `next_after`) |
| `subscribe` | `room_id`, omitted or `null` to cancel | `subscribed` with `snapshot` when subscribed |

Member specs (`member_spec`) declare their own `kind`:

- **`existing_session`**: Supplies an open root's canonical `session_id` and optionally overrides its display `handle`.
- **`inline_agent`**: Supplies `handle`, optional `profile` (resolved once at creation as a prefill baseline), `role_prompt` (required without `profile`), `chat_only` (when `true`, creates a `tools: []`, `raw_prompt: true` root without requiring `workdir` and rejects tool re-enablement on later bindings; when `false`, requires an absolute existing `workdir`), and optional `provider`, `model`, and `reasoning_effort` overrides.

Each membership receives a stable `member_id` (removing and re-adding allocates a fresh `member_id`, invalidating stale drafts and queues). Handles are unique case-insensitively within a room, and `all` is reserved. `edit` applies field patches atomically in one transaction (last write wins per field, rejecting edits referencing removed `member_id`s or pacing/membership changes while a Banter exchange is active). Inline member creation runs under the exclusive service gate with per-Session staging markers cleared on room commit and discarded on failure or startup recovery while preserving existing Sessions.

```json
{"kind":"room","id":"r1","operation":"create","title":"FE/BE Sync","mode":"mention","members":[{"kind":"inline_agent","handle":"backend","role_prompt":"Own backend API changes.","chat_only":false,"workdir":"/work/backend"}]}
{"kind":"room","id":"r2","operation":"post","room_id":"<room-id>","content":"@backend Check /api/login schema.","delivery":"auto"}
```

- **Snapshots, summaries, and members**: `list` returns compact `RoomSummary` objects (`room_id`, `title`, `mode`, `archived`, `handles`, `updated_at`) bounded by a 128-room ceiling so replies fit comfortably within the 1 MiB wire limit. A `RoomSnapshot` contains `room_id`, `title`, `mode` (`mention` or `banter`), `archived`, `created_at`, `updated_at`, `latest_seq`, and `members`. Each `RoomMember` carries `member_id`, `session_id`, `handle`, `chat_only`, `muted`, optional live `state`, `pending_wakes`, optional `turn_active`, and optional `question`. A pending `question` is exposed only when it belongs to this room's attached turn and isolated receipt (capped at a 4 KiB UTF-8 preview so multi-member snapshots stay within the wire limit, with full details in the Session view), and answers submit through the existing Session `answer` request (matching the exact `question_id`). Member turn cancellation uses Session `control` `cancel`.
- **Messages, delivery, and limits**: Messages carry `room_id`, strictly increasing `seq`, `id`, `sender_kind` (`user`, `agent`, or `system`), optional `member_id` and `session_id`, `handle`, `content`, and `created_at`. Content is capped at 16 KiB, rooms at 16 members and 128 retained rooms total, and `history` returns fixed 8-message pages within the wire limit. Human `post` deduplicates retries durably by client request ID and payload digest directly on the message row without double-enqueueing wakes.
- **Subscriptions**: Each connection can follow one room independently of its Session subscription. Subscribed connections receive `room_message`, `room_delta`, `room_updated`, and `room_deleted`.

### Routing modes and deliveries

Rooms support two explicit pacing modes and never trigger wakes implicitly from `@mentions` in agent prose:

- **`mention` (technical roundtable)**: `post` accepts `auto` (waking eligible unmuted `@handle` or `@all` targets named in the user post, or recording without waking when none are named) or `note_only` (recording without waking). The host validates every target atomically (enrolled, open, unmuted, room active, queue capacity available), refusing the post if any target is invalid. Agents trigger cross-member handoffs explicitly through [`room_send`](execution.md#room-messages) bound to their originating turn under an internal bounded relay budget. Unposted final assistant turns publish automatically to the room as notes (truncating past 16 KiB with a plain-text Session locator).
- **`banter` (sequential roleplay/chitchat)**: `post` accepts `auto` or `note_only`, and `continue` starts the next sequential beat when the room has no active or pending deliveries. `auto` and `continue` select up to 2 eligible unmuted members (explicit `@handle` matches first, filled round-robin after the last speaking agent) and execute strictly one in-flight wake per room so speaker 2 wakes only after speaker 1 commits its reply to `room_messages`. Cancelling, interrupting, or failing speaker 1 aborts the remaining batch. `banter` and `chat_only` members receive clean script-formatted shared dialogue (`You: ...`, `<handle>: ...`) without engineering harness headers.

Rooms persist in `channels.sqlite` (schema v3; opening a legacy v1 or v2 store resets old channel tables while preserving `session_profiles`, and unknown future schema versions are rejected). The room router aligns scheduling with the Host's actual isolated-admission state (`Ready`, `Busy`, `OrdinaryQueued`, or `Unavailable`), prioritizing ordinary queued input and persisting pending/dispatched wakes with stable input `MessageId`s (deleted on settlement) so startup recovery checks `agent.sqlite` attachment without replaying external side effects.

## Notifications

| `kind` | meaning |
|---|---|
| `host` | First message: `host` object with `instance` and tagged `mode` (`standalone` or `shared`). |
| `session` | Session state update in `snapshot`. |
| `startup_notice` | Host startup diagnostic with `instance`, `index`, and `text`. |
| `message` | Stored message record in `message`. |
| `task` | Task state change in `task`. |
| `delta` | Provisional `text` for the step following message `after`; `reasoning` flags visible reasoning. |
| `turn_finished` | Isolated turn completion boundary carrying `session` and the originating `input` receipt (sent to subscribed connections after the turn's final committed records and before any subsequent turn begins). |
| `accepted` | Committed input, control, or answer: `id` (request ID), `session`, `input` (message ID for `message`, `"control-" + id` for `control`, or `question_id` for `answer`), and `sequence`. |
| `problem` | Refusal, error, or host diagnostic. The nested `problem` object contains `code`, `text`, and optional `id` (request ID) and `session` fields. |
| `quitting` | Host shutdown started (carries requester's `id`; cleanup may still be finishing). |
| `subscribed` | Reply to `subscribe`: `id` and optional canonical `session_id`. |
| `btw` | Caller-local reply to `btw`: `id`, `session`, and `answer`. |
| `host_status` | Reply to `host_status`: `id` and `status`. |
| `deleted` | Reply to `delete_session`: `id`, canonical `session_id`, and `deleted_count`. |
| `sessions`, `history`, `settings`, `available_models`, `capabilities` | Query replies with `id` and typed `items`. |
| `profile`, `room` | Correlated replies with `id` and typed `items`. |
| `room_updated` | Updated room `snapshot`. |
| `room_deleted` | Removed `room_id`. The host sends it to connections subscribed to that room. |
| `room_message` | Committed room `message` with top-level `room_id`, optional `session_id`, and `handle`. |
| `room_delta` | Provisional assistant `text` with `room_id`, `session_id`, and `handle`. |
| `renamed` | Reply to `rename`: `id` and `session`. |

Problem codes (`problem.code`):

| `code` | meaning |
|---|---|
| `invalid_request` | Request failed decoding, validation, or incoming socket frame size limits. |
| `refused` | Declined due to current state or a policy rule. |
| `not_found` | The Session targeted by deletion does not exist. |
| `active_subtree` | Deletion of an open or active Session subtree requires force. |
| `too_large` | An outgoing client request or host notification exceeded its frame size limit. |
| `unavailable` | Host or Session is stopping, request timed out, or a provider retry is pending. |
| `internal` | Unexpected host error; other requests continue normally. |

[`protocol.schema.json`](../src/Galatea.App/Protocol/protocol.schema.json) is the generated JSON Schema for every request and notification. A test fails when it drifts; regenerate it with `GALATEA_UPDATE_SCHEMA=1`. Both ends decode strictly and reject unknown fields. Host payloads omit absent members and never emit `null`; requests accept `null` only where documented.

### Session snapshots

| field | meaning |
|---|---|
| `session`, `selector`, `title`, `parent`, `preview` | Canonical ID, client selector, display title, optional parent ID, and first user message excerpt (capped at 256 bytes). |
| `state` | `idle`, `running`, `waiting` (open prompt), or `closed`. |
| `stepping` | Whether a model step is currently active (`state` can still be `running` for background tasks alone). |
| `binding` | Optional provider name, model, reasoning effort, working directory, selected tools, and `permission_mode` (`auto`, `ask`, `plan`, or `bypass`). |
| `question` | Oldest open permission prompt or `ask_user` question, if any. |
| `todos` | Active branch checklist entries (`title` and `status`: `pending`, `in_progress`, `done`, `blocked`, or `skipped`). Omitted when empty or cleared. |
| `root`, `budget_limit`, `tokens_charged` | Root Session ID (budget owner), optional limit, and recorded spend (root spend includes descendants). |
| `profile` | Name of the bound root Session profile, when present. |
| `workspace_write` | `true` for a child with a writable workspace. Omitted otherwise. |
| `head` | Newest message ID on the active path (omitted before the first message). |
| `context` | `window_tokens` (`contextWindow - reservedOutput`) and optional `estimated_tokens` (included on live snapshots and single-Session queries, omitted on handshake and list pages). |
| `instance` | Publishing host instance ID. |

A parked turn reports `state: waiting` with its open question and no active model step. A prompt uses a waiting task snapshot. After settlement, the host publishes the matched result for the original call. A background reply carries a live task handle and is followed by its task notification.

Each `sessions` list item pairs `snapshot` with `activity`, `priority` (`0` attention, `1` running, `2` idle), and `last_activity`. Pagination uses a keyset cursor (`priority:lastActivity:session`) so unrelated Session updates above the boundary do not shift offsets to skip or duplicate rows, and stops a page early (emitting at least one row) when needed to stay within the reply byte budget; malformed cursors return `invalid_request`.

### Messages and tasks

Stored messages have `id`, `session`, `parent`, `sequence`, and a tagged `body`:

| `body` kind | fields |
|---|---|
| `input` | `source` (`user`, `agent` with `session`, `task` with `task`, or `harness` with `name`), `content`, and `queued`. |
| `assistant` | `content`, optional `reasoning`, and `tool_calls` (`id`, `name`, `arguments`, `arguments_complete`, optional `subject`). |
| `result` | `call_id` and tagged `reply` (`finished` with `outcome`, or `started` with `task` ID). |
| `summary`, `notice` | `content` with `text` and `complete`. |

Input and assistant `content` carry up to 32 `parts`, `part_count`, and `complete` (when `false`, read full text via `record_text`). Parts are tagged objects: `text` (`text`), `image` (`reference`, `media_type`), or `saved` (`reference`, `preview`), with `byte_length` on file references when available.

A `task` carries `id`, `session`, `call_id`, `name`, `arguments`, `state` (`pending`, `waiting`, `running`, or `done` with `outcome` containing `kind`, `text`, `complete`), optional `started_at_ms`, and `summary`. `summary` has `action` (the raw tool name) plus optional `subject` and `outcome` derived by the host for generic display. Prompt `question.id` is `<assistantMessageId>/<callId>`.

## History

`history` requires `session_id` and a `view`. It returns a tagged `items` object without starting model work. Each `kind` determines the payload field.

- `conversation` carries a `page` with messages along the active path (oldest first) and their referenced tasks, read in one bounded SQLite transaction without loading unrequested history or exposing hidden isolated inputs in the snapshot watermark. Backward `cursor` values anchor to immutable message IDs (original tip and exclusive boundary) and return `refused` after any rewind that removes the anchor; forward `after` requests verify the named sequence still belongs to the active branch or ordinary queue and return `refused` when invalidated. Text search materializes bounded batches while keeping the issuing turn of any matching result.
- `record_text` carries a `slice` of a UTF-8 byte range from one field on a message (`record` is the message ID) or tool call (`record` is `<messageId>/<callId>`). `field` defaults to `text` and also accepts `reasoning`, `arguments`, `diff`, or `part:<index>` for inline or saved text parts. Slices align to UTF-8 character boundaries. The byte length of `text` equals `range_end - range_start`. `complete` is true when `range_end` reaches `total_bytes`.
- `input_draft` carries a `draft` with stored user input text. Use it to restore a rewound prompt into the composer.
- `context` takes only `session_id` and returns `breakdown`. The reply includes `context_window`, `reserved_output`, `usable_window`, `estimated_input`, and `anchored_to_reported`. The token categories are `system_instructions_tokens`, `builtin_tools_tokens`, `mcp_tools_tokens`, `user_tokens`, `assistant_tokens`, `tool_results_tokens`, and `summary_and_notices_tokens`. It also includes `microcompacted_results`, `image_parts`, optional `cache_audit`, `spent` with `input`, `output`, `cache_read`, and `cache_write`, and up to five `top_consumers` with `kind`, `label`, and `estimated_tokens`. See [Context breakdown](agent.md#context-breakdown) for accounting.
- `request_preview` takes `session_id` and a nonnegative `offset`, returning bounded 64-entry pages in `preview`. Each page carries `preview_at_current_head` (Session/head/model/mode metadata, `prefix_frozen`, host-redacted `instructions` byte count and SHA-256 fingerprint, `queued_count`, `suspended_tool_turn`, `prospective_compaction`, token estimates, and summary `cache_audit`), plus paged `tools`, `messages`, `queued`, `cache_turns`, `notes`, and optional `next_offset`. Arbitrary instruction text, untrusted tool descriptions/schemas, and conversation payloads are redacted on the host and never emitted as plaintext.

The protocol has no file-browsing endpoints; local clients complete `@path` directly against the working directory.

A tool outcome can carry an optional `diff` text preview. Read the full patch with the `diff` field of the call's `record_text` request when the preview is incomplete.

## Settings

Send `{"kind":"settings","id":"read","operation":"get"}` to retrieve a snapshot. The reply carries the following fields in `items`.

| field | value |
|---|---|
| `config` | The complete validated [backend configuration](configuration.md#backend-configuration). Unset sections and fields are omitted. |
| `version` | An opaque content version of the saved file. Pass this value back as `expected_version`. |
| `saved` | Resolved default model and provider details when a default is configured (including optional `reasoning_summary`). Credentials appear as reference names or paths. |
| `project` | Resolved model and provider defaults for the optional `workdir`. |
| `provider_models` | Explicitly configured model suggestions by provider name, independent of the bundled image-capability catalog. Clients can also accept a model ID from the user. |
| `provider_readiness` | Map from configured provider names to `ProviderReadiness` objects with required `credential_present` (boolean) and `status` (display text). API-key checks test host env presence (`key_env`) or owner-only key file validity (`key_file`); ChatGPT checks read local registration state without network calls or leaking secrets. |
| `default_chatgpt` | Optional `ChatGptReadiness` (`status`, optional `next_command`, `can_query`, and optional sanitized `email`) inspecting the default `chatgpt/default.json` registration read-only for setup. |
| `preset_env_present` | Present starter credential references: `ANTHROPIC_API_KEY`, `OPENAI_API_KEY`, `DEEPSEEK_API_KEY`, `GEMINI_API_KEY`, `DASHSCOPE_API_KEY`, `MOONSHOT_API_KEY`, `ZHIPU_API_KEY`, `XAI_API_KEY`, or `CHATGPT_AUTH_FILE` for the default `chatgpt/default.json` registration. Contains names only. |
| `model_choices`, `reasoning_choices` | Configured model IDs and reasoning levels for the project or saved default model, including any configured custom effort. |
| `restart_required` | `true` if the saved MCP configuration differs from the last successfully loaded configuration. |
| `notices` | Optional messages from the reload, including a failure to activate newly saved MCP settings. The host may summarize omitted notices to fit the reply byte limit. |

`SettingsSnapshot` includes the additive `provider_readiness` and `preset_env_present` fields (plus optional `default_chatgpt`) as defined in the [protocol schema](../src/Galatea.App/Protocol/protocol.schema.json). They reveal no secret values and do not test remote authentication. See [Setup wizard](configuration.md#setup-wizard) for host restart and setup behavior.

An update replaces each supplied top-level section in one transaction from the client's perspective. Omitted sections retain their saved values. A `null` section removes it and restores its default. Send dependent changes together, for example when introducing a provider and selecting it.

```json
{"kind":"settings","id":"write","operation":"update","expected_version":"<version>","values":{"providers":{"local":{"kind":"openai-compat","base_url":"http://localhost:8000/v1","key_env":"LOCAL_API_KEY"}},"model":{"provider":"local","model":"main"},"classifier_model":null}}
```

The host refuses stale versions and validates the entire candidate with the same rules as a file load. A successful update atomically replaces the file and returns the resulting snapshot. Settings replies are bounded by the client protocol line limit. Providers and model defaults apply to new Sessions and explicit provider binds. Existing Sessions keep their main bindings and modes. Classifier, permission rules, shell environment, and hooks apply to later operations. An update supplying `mcp` attempts to activate the saved mounts and rescan Skills before replying. If activation fails, the reply includes the saved configuration and a notice. The previous tool catalog remains active.

Send `{"kind":"settings","id":"reload-tools","operation":"reload"}` to re-read `config.json` and reload MCP mounts and Skills. The reply carries the updated settings with any notices. A failed reload returns a correlated `problem`. The host publishes updated Session snapshots to attached clients.

Capability queries take an optional `session_id`, optional `profile` (for unbound drafts), `query`, optional `cursor`, and `page_size` (default `30`), matching `query` across tool `name`, `description`, and `source` without invoking tools, models, or credentials. Each reply carries the echoed optional `session_id`, optional `cursor`, `entries` (`name`, `description` capped at 1,024 UTF-8 bytes, optional `description_truncated`, `source`, and `selected`), and optional `inherited_tools` on the unfiltered first page of a draft query so clients can preserve off-page inherited selections when toggling filtered entries.

Send `{"kind":"settings","id":"models","operation":"available_models","provider":"team"}` to query a configured provider. Omitting `provider` selects the default ChatGPT registration. The host reads the configured credential and enforces a 15-second deadline. ChatGPT uses the shared registration pin and refresh lock. Each reply echoes the provider and lists up to 1,000 visible models (200 for Anthropic) with `slug`, `display_name`, and optional `reasoning_levels` and `default_reasoning_level`. The serialized catalog has a 768 KiB budget so the reply fits the 1 MiB transport frame. An empty levels array explicitly disables effort. An omitted array allows catalog lookup. Failures return a correlated `problem`.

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
