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
- A new selector accepts optional `profile`, `raw_prompt`, `provider`, `model`, `reasoning_effort`, `permission_mode`, `tools`, and `instructions`. Explicit settings override [profile defaults](configuration.md#profiles). Provider names refer to the host's configured definitions. An empty tool list offers no tools. Instructions must be strict UTF-8 and fit in 64 KiB.
- The Session stores the selected text for its [system prompt prefix](configuration.md#user-and-workspace-instructions). A true `raw_prompt` uses that text as the complete system prompt. With a profile and a false `raw_prompt`, the selected text replaces the default persona and the host includes its tool and workspace guidance.
- An existing Session accepts optional `require_idle: true` to atomically refuse admission while the Session is busy, queued, or waiting, plus optional `idle_overrides` (`binding` and/or `max_budget`, valid only with `require_idle: true`) committed in the same transaction as the accepted input and left untouched on refusal. An existing selector also accepts `workdir` for redelivery compatibility; other creation fields require a new selector or exact redelivery.

The host commits before sending `accepted`. Reusing `id` with the same payload returns the original receipt; reusing `id` with a different payload is refused. Input sent during an active model step queues until the step ends without interrupting it (capped at 64 pending client-submitted queued inputs per Session, checked after idempotency redelivery).

```json
{"kind":"message","id":"m1","session":"main","text":"Run the tests.","workdir":"/work/project"}
```

### Controls

| `control` | fields | effect |
|---|---|---|
| `cancel` | `session` | Interrupt the active model step; background tasks continue. |
| `close` | `session` | Close the Session and descendants, stop their work, and refuse new input. |
| `compact` | `session`, optional `focus` (up to 4 KiB UTF-8) | Request a full compaction summary, optionally steered by `focus`. The host refuses it while a step is running or a turn is suspended. |
| `rewind` | `session`, `before_input` | Move `head` to the parent of the named user input on the active path. |
| `fork` | `session`, `selector`, optional `before_input` | Create a new Session from the active path (optionally ending before `before_input`). |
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

## Channels

Send `kind: "channel"` with an `operation` and `id`. The reply carries the same `id` and an `items` object with its own `kind`. Operations on one room use the canonical `channel_id` returned at creation.

| `operation` | additional fields | reply `items.kind` and fields |
|---|---|---|
| `list` | Optional `after` channel ID and `page_size` | `listed` with `channels` and optional `next_after` |
| `create` | `channel_kind` (`group` or `dm`), `title`, optional `ttl_budget`, `members`, and `coordinator` | `created` with `snapshot` |
| `get` | `channel_id` | `found` with `snapshot` |
| `update` | `channel_id` and at least one of `title`, `ttl_budget`, `archived`, and `coordinator` | `updated` with `snapshot` |
| `delete` | `channel_id` | `deleted` with `channel_id` |
| `add_member` | `channel_id`, `member_spec` | `member_added` with `snapshot` |
| `remove_member` | `channel_id`, `handle` | `member_removed` with `snapshot` |
| `set_muted` | `channel_id`, `handle`, `muted` | `muted` with `snapshot` |
| `post` | `channel_id`, `content`, optional human `handle` | `posted` with `message` |
| `trigger` | `channel_id`, Session member `handle` | `triggered` with `channel_id` and `handle` |
| `history` | `channel_id`, optional exclusive `after` sequence and `page_size` | `history` with `page` containing `channel_id`, `messages`, and optional `next_after` |
| `subscribe` | `channel_id`, omitted or `null` to cancel | `subscribed` with `snapshot` when subscribed |

Member specs (`member_spec`) declare their own `kind`:

- **`human`**: Supplies `handle`.
- **`session`**: Supplies an open root's canonical `session_id` and optionally overrides its default `handle`.
- **`profile`**: Supplies `profile` and an existing absolute `workdir` to create a fresh root, with optional `handle`, `provider`, `model`, and `reasoning_effort` overrides.

Handles match case-insensitively within a room, and `all` is reserved. Malformed member specs return `invalid_request`, and the host validates Session, profile, and working-directory availability. A group created with an empty or omitted member list starts with human `user`, whereas a DM starts with two members (posting to an incomplete DM requires adding a second member).

```json
{"kind":"channel","id":"c1","operation":"create","channel_kind":"group","title":"Review","members":[{"kind":"human","handle":"user"},{"kind":"profile","profile":"reviewer","workdir":"/work/project"}]}
{"kind":"channel","id":"c2","operation":"post","channel_id":"<channel-id>","content":"@reviewer Please review the change."}
```

- **Snapshots and members**: A snapshot contains `channel_id`, `kind`, `title`, `ttl_budget`, `archived`, creation and update timestamps (Unix ms), `latest_seq`, `members`, and (for coordinated groups) the canonical `coordinator` handle. Each member carries `actor_kind`, `actor_id`, `handle`, `muted`, `last_seen_seq`, `joined_at`, and live `state` for Session members; new memberships start with an unread timeline. An active channel turn exposes any pending `question` (`id`, `kind`, `text`, `options`) only in the originating channel—settle or cancel it with `answer` or `control: "cancel"` targeting that member's Session ID.
- **Messages and limits**: Messages carry `channel_id`, a strictly increasing `seq` (gaps are expected across rooms), `id`, `sender_kind` (`human`, `session`, or `system`), `sender_id`, optional `session_id`, `handle`, `content`, recognized `mentions`, and `created_at`. History pages hold at most 16 messages and advance with `next_after`. Content is capped at 16 KiB and groups at 16 members; a `post` without `handle` uses the sole human member. `post` honors request `id` idempotency within each channel: retrying the same `id` with matching handle and content returns the original `posted` receipt without duplicating the message, relay, or wakes (even if room state changed), while reusing `id` with different payload is refused.
- **Subscriptions**: Each connection can follow one channel independently of its Session subscription. Subscribed connections receive `channel_message`, `channel_delta`, `channel_updated`, and `channel_deleted`; query `history` after the latest held `seq` on reconnect or selection change to repair gaps. Channel deltas carry provisional assistant text from the active channel turn, while later private continuations (such as background tool or child reports) stay in the Session.

### Routing, coordinators, and relays

A group without a coordinator runs in **Peer** mode; setting `coordinator` to an open, unmuted root Session member's handle switches it to **Single-Coordinator** mode. Omit `coordinator` in `update` to keep the current assignment, send `null` to clear it, and clear or reassign it before muting or removing that member.

| mode | sender | who wakes |
|---|---|---|
| DM | either member | The other unmuted Session member |
| Peer group | any member | Explicitly mentioned unmuted Sessions (humans may also use `@all`) |
| Coordinated group | human | Explicitly mentioned members, `@all` for all eligible members, or the coordinator when no eligible member is mentioned |
| Coordinated group | coordinator | Explicitly mentioned workers, or all other eligible members with `@all` (unmentioned posts wake nobody) |
| Coordinated group | worker | Only the coordinator, even if the post mentions other members |

The coordinator streams and finishes its normal assistant replies in its private Session, posting to the backstage channel via [channel tools](execution.md#channel-messages). Other Session members publish their final replies directly to the channel; replies exceeding 16 KiB reserve room within the limit for a plain-text truncation locator (`[Truncated at 16 KiB; full reply in Session <session_id>, message <message_id>.]`) and route only `@mentions` whose full span fits inside the retained prefix. If a non-coordinator turn with public reply scope ends without a publishable reply, the channel posts `"@<handle> ended its turn without a reply."` (which also wakes an eligible coordinator in the same relay).

Each human post or explicit `trigger` starts a relay with the channel's `ttl_budget` (1–128; default 6 for DMs and peer groups, 24 for coordinated groups). Each newly queued agent-to-agent wake spends one step, including wakes triggered by posts across channels during the same turn, while wakes for the same member, channel, and relay coalesce without spending extra steps. Busy members keep pending wakes (later reads can cover an earlier wake, though `trigger` still requests a reply), and a channel receives one system notice per relay when the budget first blocks an automatic wake.

Channels persist in `channels.sqlite` (schema v2, migrating v1 automatically on startup). A member's `last_seen_seq` advances only once its isolated turn durably attaches in `agent.sqlite` (never on enqueue), so cancellations or restarts before attachment leave messages unread for the next wake. Closing or deleting a Session removes its memberships and clears any coordinator assignment; removing a DM member revokes its pending wakes and active public reply scope. Archiving stops new posts and wakes, while deleting removes the timeline and memberships without touching member Sessions.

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
| `problem` | Refusal, error, or host diagnostic. The nested `problem` object contains `code`, `text`, and optional `id` (request ID) and `session` fields. |
| `quitting` | Host shutdown started (carries requester's `id`; cleanup may still be finishing). |
| `subscribed` | Reply to `subscribe`: `id` and optional canonical `session_id`. |
| `btw` | Caller-local reply to `btw`: `id`, `session`, and `answer`. |
| `host_status` | Reply to `host_status`: `id` and `status`. |
| `deleted` | Reply to `delete_session`: `id`, canonical `session_id`, and `deleted_count`. |
| `sessions`, `history`, `settings`, `available_models`, `capabilities` | Query replies with `id` and typed `items`. |
| `profile`, `channel` | Correlated replies with `id` and typed `items`. |
| `channel_updated` | Updated channel `snapshot`. |
| `channel_deleted` | Removed `channel_id`. The host sends it only to connections subscribed to that channel. |
| `channel_message` | Committed channel `message` with top-level `channel_id`, optional `session_id`, and `handle`. |
| `channel_delta` | Provisional assistant `text` with `channel_id`, `session_id`, and `handle`. |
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
| `provider_readiness` | Map from configured provider names to `ProviderReadiness` objects with required `credential_present` (boolean) and `status` (display text). API-key checks test host env presence; ChatGPT checks read local registration state without network calls or leaking secrets. |
| `default_chatgpt` | Optional `ChatGptReadiness` (`status`, optional `next_command`, `can_query`, and optional sanitized `email`) inspecting the default `chatgpt/default.json` registration read-only for setup. |
| `preset_env_present` | Present starter credential references: `ANTHROPIC_API_KEY`, `OPENAI_API_KEY`, `DEEPSEEK_API_KEY`, or `CHATGPT_AUTH_FILE` for the default `chatgpt/default.json` registration. Contains names only. |
| `model_choices`, `reasoning_choices` | Available suggestions across the configuration. |
| `restart_required` | `true` if the saved MCP configuration differs from the last successfully loaded configuration. |
| `notices` | Optional messages from the reload, including a failure to activate newly saved MCP settings. The host may summarize omitted notices to fit the reply byte limit. |

`SettingsSnapshot` includes the additive `provider_readiness` and `preset_env_present` fields (plus optional `default_chatgpt`) as defined in the [protocol schema](../src/Galatea.App/Protocol/protocol.schema.json). They reveal no secret values and do not test remote authentication. See [Quick setup](configuration.md#quick-setup) for host restart and setup behavior.

An update replaces each supplied top-level section in one transaction from the client's perspective. Omitted sections retain their saved values. A `null` section removes it and restores its default. Send dependent changes together, for example when introducing a provider and selecting it.

```json
{"kind":"settings","id":"write","operation":"update","expected_version":"<version>","values":{"providers":{"local":{"kind":"openai-compat","base_url":"http://localhost:8000/v1","key_env":"LOCAL_API_KEY"}},"model":{"provider":"local","model":"main"},"classifier_model":null}}
```

The host refuses stale versions and validates the entire candidate with the same rules as a file load. A successful update atomically replaces the file and returns the resulting snapshot. Settings replies are bounded by the client protocol line limit. Providers and model defaults apply to new Sessions and explicit provider binds. Existing Sessions keep their main bindings and modes. Classifier, permission rules, shell environment, and hooks apply to later operations. An update supplying `mcp` attempts to activate the saved mounts and rescan Skills before replying. If activation fails, the reply includes the saved configuration and a notice. The previous tool catalog remains active.

Send `{"kind":"settings","id":"reload-tools","operation":"reload"}` to re-read `config.json` and reload MCP mounts and Skills. The reply carries the updated settings with any notices. A failed reload returns a correlated `problem`. The host publishes updated Session snapshots to attached clients.

Capability queries take an optional `session_id`, optional `profile` (for unbound drafts), `query`, optional `cursor`, and `page_size` (default `30`), matching `query` across tool `name`, `description`, and `source` without invoking tools, models, or credentials. Each reply carries the echoed optional `session_id`, optional `cursor`, `entries` (`name`, `description` capped at 1,024 UTF-8 bytes, optional `description_truncated`, `source`, and `selected`), and optional `inherited_tools` on the unfiltered first page of a draft query so clients can preserve off-page inherited selections when toggling filtered entries.

Send `{"kind":"settings","id":"models","operation":"available_models","provider":"chatgpt"}` (or omit `provider` to query the default `chatgpt/default.json` registration) to discover visible ChatGPT models on demand. The protocol accepts only configured ChatGPT provider names or the default registration, never arbitrary filesystem paths. Model discovery runs on the host's non-blocking bypass queue (without holding Settings or Session locks, enforcing a 15-second timeout and cancelling its wait if the client disconnects) while reusing the host's shared `RegistrationSources` pinning and refresh lock. It replies with `available_models` carrying the optional echoed `provider` and ordered `models` (`slug`, `display_name`), or a correlated `problem` (directing the user to `/stop-host` if the registration path changed account after pinning).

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
