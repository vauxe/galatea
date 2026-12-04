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
| `profile` | List, read, save, or delete single-Session templates | `profile` |
| `group_preset` | List, read, save, snapshot a Group into, or delete reusable team templates | `group_preset` |
| `group` | List (paginated), create, create from preset, edit, delete, post, continue, read, or subscribe to a Group | `group` |
| `worktree` | List (paginated), apply a sealed checkout to a clean repository, reclaim one sealed/pending/ownerless checkout, or prune eligible sealed managed worktrees without deleting Session history | `worktree` |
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
| `fork` | `session`, `selector`, optional `before_input` | Create a new Session from the active path (optionally ending before `before_input`). A tool call with no recorded result at the fork point gets an `Unknown` result in the copy; its task stays in the source Session. Forking a Session backed by an active or sealed worktree mounts that worktree read-only; if the worktree has already been reclaimed, the fork retains the conversation with `Workspace.None`. |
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

`btw` takes a canonical `session_id` (nonblank up to 256 UTF-8 bytes) and `question` (nonblank up to 32 KiB UTF-8). The host admits it only for an open, idle standalone Session (refusing Sessions that belong to a Group) with no suspended turn, unfinished tasks, or queued work, and dispatches the model call without blocking subsequent requests (such as `control` `cancel`) on the same connection. The correlated `btw` reply carries `id`, `session`, and `answer` to the requesting client only, leaving the message tree and `ContextView` unchanged while recording reported token spend. See [Ephemeral side questions](agent.md#ephemeral-side-questions).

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

## Groups

Send `kind: "group"` with an `operation` and `id`, or `kind: "group_preset"` for reusable team templates (`list`, `get`, `save`, `save_group`, `delete` under `<GALATEA_HOME>/groups/<name>.json`). Replies carry the same `id` and a typed `items` object. Operations on one Group use the canonical `group_id` returned at creation.

| `operation` | additional fields | reply `items.kind` and fields |
|---|---|---|
| `list` | optional `cursor` | `listed` with byte-budgeted `groups` (`GroupSummary` entries) and optional `next_cursor` |
| `create` | `title` and `members` | `saved` with `snapshot` |
| `create_from_preset` | `name` (saved preset name) and `workdir` (absolute target directory) | `saved` with `snapshot` |
| `edit` | `group_id` and `changes` (`title`, `archived`, `clear_coordinator`, `additions`, `members` remove/mute/coordinator edits keyed by `session_id`) | `saved` with `snapshot` |
| `delete` | `group_id` | `deleted` with `group_id` |
| `post` | `group_id`, `content`, and explicit `dispatch` (`note_only`, `coordinator`, `all` with `order`, or `handles` with `handles` and `order`) | `posted` with `message` |
| `continue` | `group_id` (valid in any non-archived Group with at least one eligible open unmuted member) | `continued` with `group_id` |
| `history` | `group_id` and optional exclusive `after` sequence | `history` with `page` (`group_id`, up to 8 `messages`, optional `next_after`) |
| `subscribe` | `group_id`, omitted or `null` to cancel | `subscribed` with `snapshot` when subscribed |

Member specs (`member_spec`) declare their own `kind`:

- **`existing_session`**: Supplies an open, idle, unqueued, ungrouped root's canonical `session_id`, optional display `handle`, and `is_coordinator` boolean.
- **`inline_agent`**: Supplies `handle`, optional `profile` (resolved once at creation as a prefill baseline), optional `role_prompt` (omitting both `profile` and `role_prompt` uses the default Session instructions), `is_coordinator` boolean, `workspace` (`none`, `dir_ro`, `dir_rw`, or `worktree`), `workdir` (required absolute path when `workspace` is not `none`), and optional `provider`, `model`, and `reasoning_effort` (`null` clears inherited effort; omitting inherits defaults).

Group members are always `Root` Sessions (`parent_id IS NULL`), each Session belongs to at most one Group (`UNIQUE(session_id)`), and direct human `message` and `btw` requests against a grouped Session are refused until the Session is removed from its Group. Handles are unique case-insensitively within a Group (`^[a-zA-Z0-9][a-zA-Z0-9_-]{0,63}$`, `all` is reserved), and at most one member may hold `is_coordinator: true` (acting as the optional default recipient for unmentioned human posts). `edit` validates preconditions before acquiring worktrees, commits atomically in `galatea.sqlite` (reclaiming freshly created clean worktrees on failure), and cancels affected wakes and their remaining serial suffix before removing or muting members.

```json
{"kind":"group","id":"g1","operation":"create","title":"FE/BE Sync","members":[{"kind":"inline_agent","handle":"backend","is_coordinator":false,"workspace":"worktree","role_prompt":"Own backend API changes.","workdir":"/work/backend"}]}
{"kind":"group","id":"g2","operation":"post","group_id":"<group-id>","content":"@backend Check /api/login schema.","dispatch":{"kind":"handles","handles":["backend"],"order":"parallel"}}
```

- **Snapshots, summaries, and members**: `list` paginates `GroupSummary` entries (`group_id`, `title`, `archived`, optional `coordinator`, `handles`, `updated_at`) with a byte-budgeted cursor (`next_cursor`) so responses stay under the 1 MiB wire frame without imposing an artificial Group count cap. A `GroupSnapshot` contains `group_id`, `title`, `archived`, `created_at`, `updated_at`, `latest_seq`, and `members`. Each `GroupMember` carries `session_id`, `handle`, `is_coordinator`, `workspace` (`none`, `dir_ro`, `dir_rw`, or `worktree`), optional `worktree_id`, `muted`, optional live `state`, `pending_wakes`, optional `turn_active`, and optional `question` (scoped to this Group's active wake turn and capped at a 4 KiB UTF-8 preview; answers submit through Session `answer` and cancellations through Session `control` `cancel`).
- **Messages and delivery**: Messages carry `group_id`, strictly increasing `seq`, `id`, `sender_kind` (`user`, `agent`, or `system`), optional `session_id`, `handle`, `content`, and `created_at`. Content is capped at 16 KiB and `history` returns fixed 8-message pages within the wire limit, with no artificial member count or retained Group count cap (consecutive automatic agent-to-agent wakes pause by default at `HostConfig.maxGroupAutoHops` = 24 until a human post or `continue` resets `agent_hops`). Human `post` deduplicates retries durably by client request ID and normalized payload digest in `StoreGroups` without double-enqueueing wakes.
- **Subscriptions**: Each connection can follow one Group independently of its Session subscription. Subscribed connections receive `group_message`, `group_delta`, `group_updated`, and `group_deleted`.

### Dispatch and ordering

Groups have no separate pacing modes (`Mention` or `Turn`) and never trigger wakes implicitly from `@mentions` in agent prose. Parallel and serial wakes coexist in the same Group via explicit per-post `dispatch` and `order` (`parallel` or `serial`):

- **Explicit user dispatch**: Clients resolve and display the intended recipient set before sending (`note_only` records without waking; `coordinator` targets the active unmuted Coordinator and refuses if missing or muted rather than expanding to `@all`; `all` wakes all eligible open unmuted members in `order`; `handles` wakes named eligible members in caller-supplied `order`).
- **Parallel vs serial wakes**: Parallel wakes (`order: "parallel"`) coalesce by `trigger_seq` so duplicate wakes never trigger empty turns while preserving newly arrived wakes with higher `trigger_seq`. Serial chains (`order: "serial"`) persist explicit `(chain_id, step_no)` steps so each speaker runs after its predecessor commits and sees the updated timeline; failing, cancelling, muting, or removing a step cancels its remaining suffix with a system notice without blocking independent parallel wakes or other chains. `continue` wakes the next eligible member after the last speaking agent (wrapping around in deterministic `position` order) in any Group.
- **Peer wakes and neutral timelines**: Any open, unmuted member can post and trigger explicit parallel or serial peer wakes via [`group_post`](execution.md#group-tools) up to `HostConfig.maxGroupAutoHops` (default 24 consecutive automatic relays before pausing for a human post or `continue`). Every member receives one neutral timeline format (`Source.Peer(PeerOrigin.Group _)`), advancing `delivered_seq` only through delivered messages while ensuring `trigger_seq` is included. Unposted final natural replies from Group-wake turns auto-publish to `group_messages` with an idempotent turn-derived `post_id` (truncating past 16 KiB with a plain-text Session locator), whereas private background `Task` and child turns stay private unless the agent explicitly calls `group_post`.

## Worktrees

Send `kind: "worktree"` with an `operation` and `id`. Replies carry `kind: "worktree"`, the same `id`, and a typed `items` object:

| `operation` | additional fields | reply `items.kind` and fields |
|---|---|---|
| `list` | optional `cursor`, optional `page_size` (`1`–`100`, default `50`) | `listed` with `worktrees` (`WorktreeSnapshot` entries with 512-byte preview `diff_summary`) and optional `cursor` |
| `apply` | `worktree_id`, `target_dir` (absolute clean repository root outside managed worktrees), `reclaim` boolean | `applied` with updated `worktree` snapshot, `target_dir`, and applied `stat` summary |
| `reclaim` | `worktree_id` (validated non-whitespace ID up to 128 UTF-8 bytes, no control characters or path separators) | `reclaimed` with updated `worktree` snapshot (`state: "reclaimed"`, Session history preserved) |
| `prune` | `all_sealed` boolean (`false` prunes only clean/merged/missing unborrowed sealed worktrees; `true` also reclaims dirty or unmerged unborrowed sealed checkouts) | `pruned` with `reclaimed_ids`, `skipped_ids`, and `failed` (`worktree_id` and `reason` entries) |

Each `WorktreeSnapshot` carries `id`, optional `owner_session` and `owner_title`, `repo_root`, `path`, `base_commit`, `state` (`creating`, `active`, `sealed`, `reclaim_pending`, or `reclaimed`), live `status` (`creating`, `active`, `clean`, `merged`, `dirty`, `unmerged`, `missing`, `reclaimed`, or `foreign`), optional `ahead_commits`, open `borrowers` count, optional `diff_summary`, `created_at`, and `updated_at`.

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
| `profile`, `group_preset`, `group`, `worktree` | Correlated replies with `id` and typed `items`. |
| `group_updated` | Updated Group `snapshot`. |
| `group_deleted` | Removed `group_id`. The host sends it to connections subscribed to that Group. |
| `group_message` | Committed Group `message` with top-level `group_id`, optional `session_id`, and `handle`. |
| `group_delta` | Provisional assistant `text` with `group_id`, `session_id`, and `handle`. |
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

[`protocol.schema.json`](../src/Galatea.Protocol/Protocol/protocol.schema.json) is the generated JSON Schema for every request and notification. A test fails when it drifts; regenerate it with `GALATEA_UPDATE_SCHEMA=1`. Both ends decode strictly and reject unknown fields. Host payloads omit absent members and never emit `null`; requests accept `null` only where documented.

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
| `profile`, `group_id` | Name of the bound Session profile and canonical Group ID, when present. |
| `workspace` | Tagged `WorkspaceSnapshot`: `none`, `dir` (`path` and strict `access`: `read_only` or `read_write`), or `worktree` (`path`, `worktree_id`, `repo_root`, `base_commit`, strict `access`: `read_only` or `read_write`, strict `state`: `creating`, `active`, `sealed`, `reclaim_pending`, or `reclaimed`, and optional `diff_summary`). |
| `head` | Newest message ID on the active path (omitted before the first message). |
| `context` | `window_tokens` (`contextWindow - reservedOutput`) and optional `estimated_tokens` (included on live snapshots and single-Session queries, omitted on handshake and list pages). |
| `instance` | Publishing host instance ID. |

A parked turn reports `state: waiting` with its open question and no active model step. A prompt uses a waiting task snapshot. After settlement, the host publishes the matched result for the original call. A background reply carries a live task handle and is followed by its task notification.

Each `sessions` list item pairs `snapshot` with `activity`, `priority` (`0` attention, `1` running, `2` idle), and `last_activity`. Pagination uses a keyset cursor (`priority:lastActivity:session`) so unrelated Session updates above the boundary do not shift offsets to skip or duplicate rows, and stops a page early (emitting at least one row) when needed to stay within the reply byte budget; malformed cursors return `invalid_request`.

### Messages and tasks

Stored messages have `id`, `session`, `parent`, `sequence`, and a tagged `body`:

| `body` kind | fields |
|---|---|
| `input` | `source` (`user`, `peer` with `origin_kind` `session` or `group` and `id`, `task` with `task`, or `system` with `name`), `content`, and `queued`. |
| `assistant` | `content`, optional `reasoning`, and `tool_calls` (`id`, `name`, `arguments`, `arguments_complete`, optional `subject`). |
| `result` | `call_id` and tagged `reply` (`finished` with `outcome`, or `started` with `task` ID). |
| `summary`, `notice` | `content` with `text` and `complete`. |

Input and assistant `content` carry up to 32 `parts`, `part_count`, and `complete` (when `false`, read full text via `record_text`). Parts are tagged objects: `text` (`text`), `image` (`reference`, `media_type`), or `saved` (`reference`, `preview`), with `byte_length` on file references when available.

A `task` carries `id`, `session`, `call_id`, `name`, `arguments`, `state` (`pending`, `waiting`, `running`, or `done` with `outcome` containing `kind`, `text`, `complete`), optional `facts` (`shell` with `exit_code` and `timed_out`), optional `started_at_ms`, and `summary`. `summary` has `action` (the raw tool name) plus optional `subject` and `outcome` derived by the host for generic display. Prompt `question.id` is `<assistantMessageId>/<callId>`.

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

`SettingsSnapshot` includes the additive `provider_readiness` and `preset_env_present` fields (plus optional `default_chatgpt`) as defined in the [protocol schema](../src/Galatea.Protocol/Protocol/protocol.schema.json). They reveal no secret values and do not test remote authentication. See [Setup wizard](configuration.md#setup-wizard) for host restart and setup behavior.

An update replaces each supplied top-level section in one transaction from the client's perspective. Omitted sections retain their saved values. A `null` section removes it and restores its default. Send dependent changes together, for example when introducing a provider and selecting it.

```json
{"kind":"settings","id":"write","operation":"update","expected_version":"<version>","values":{"providers":{"local":{"kind":"openai-compat","base_url":"http://localhost:8000/v1","key_env":"LOCAL_API_KEY"}},"model":{"provider":"local","model":"main"},"classifier_model":null}}
```

The host refuses stale versions and validates the entire candidate with the same rules as a file load. A successful update atomically replaces the file and returns the resulting snapshot. Settings replies are bounded by the client protocol line limit. Providers and model defaults apply to new Sessions and explicit provider binds. Existing Sessions keep their main bindings and modes. Classifier, permission rules, shell environment, and hooks apply to later operations. An update supplying `mcp` attempts to activate the saved mounts and rescan Skills before replying. If activation fails, the reply includes the saved configuration and a notice. The previous tool catalog remains active.

Send `{"kind":"settings","id":"reload-tools","operation":"reload"}` to re-read `config.json` and reload MCP mounts and Skills. The reply carries the updated settings with any notices. A failed reload returns a correlated `problem`. The host publishes updated Session snapshots to attached clients.

Capability queries take an optional `session_id`, optional `profile` (for unbound drafts), `query`, optional `cursor`, and `page_size` (default `30`), matching `query` across tool `name`, `description`, and `source` without invoking tools, models, or credentials. Each reply carries the echoed optional `session_id`, optional `cursor`, `entries` (`name`, `description` capped at 1,024 UTF-8 bytes, optional `description_truncated`, `source`, and `selected`), and optional `inherited_tools` on the unfiltered first page of a draft query so clients can preserve off-page inherited selections when toggling filtered entries.

Send `{"kind":"settings","id":"models","operation":"available_models","provider":"team"}` to query a configured provider. Omitting `provider` selects the default ChatGPT registration. The host reads the configured credential and enforces a 15-second deadline. ChatGPT uses the shared registration pin and refresh lock. Each reply echoes the provider and lists up to 1,000 visible models (200 for Anthropic) with `slug`, `display_name`, and optional `reasoning_levels`, `default_reasoning_level`, and `context_window` (when the endpoint advertises a total context window). The serialized catalog has a 768 KiB budget so the reply fits the 1 MiB transport frame. An empty levels array explicitly disables effort. An omitted array allows catalog lookup. Failures return a correlated `problem`.

## Local access

Every connected client acts as the host user and can inspect all Sessions in the store. OS permissions protect the `0700` data directory and `0600` socket; in-process clients pass typed values directly.

Socket lines are capped at 1 MiB before decoding and blank lines are ignored. Malformed requests return a correlated `problem` when an `id` can be decoded; invalid UTF-8 or oversized incoming lines return `invalid_request` (when applicable) and close the connection. Ordinary requests execute in order per connection; `quit_agent` can interrupt pending work and emits `quitting` before closing.

## Wire codec flow

`Galatea.Protocol` (`src/Galatea.Protocol/Protocol/`) defines the shared `Request` and `Notification` types and codecs without referencing `Galatea.Agent` domain or storage types:

```text
Client Request      -> ClientProtocol.encode -> JSON line -> Protocol.decode -> backend handler
Client Notification <- ClientProtocol.decode <- JSON line <- Protocol.encode <- backend
```

Transports use `BoundedLineReader` (`src/Galatea.Protocol/Common/BoundedIO.fs`) for bounded UTF-8 framing; App validates domain preconditions after decoding.
