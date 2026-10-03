# Client protocol

This document defines the local JSON Lines protocol and the HTTP input adapter.
Use it to connect a script or another client. It covers request validation,
admission receipts, history queries, and connection lifecycle.

The protocol is a design contract. [Implementation status](status.md) records
current support and verification. [Terminal client](terminal-client.md) defines
terminal interactions. [Client architecture](client-architecture.md) defines
implementation boundaries. [Client acceptance](client-acceptance.md) defines
acceptance requirements.

## One protocol

A **client** is a local program that uses the protocol. Examples include the
terminal interface, `open`, and scripts. A client acts for the operator; see
[Principal](#principal). A person may also type plain text into `open` stdin.

Protocol owns the shared `SessionsQuery`, `HistoryItem`, and `HistoryPart` wire
contracts. App converts retained records into these types. Tui converts them
into presentation state. Operation-specific workspace payloads and history
metadata remain JSON values.

The protocol uses UTF-8 in both directions, with one JSON object per line. Each
JSON Lines object has a limit of 1 MiB of UTF-8 bytes. The backend replaces an
oversized outbound notification with a `problem`.

`open` accepts protocol objects on stdin and writes protocol events to stdout.
If the first non-whitespace character is `{`, `open` decodes the line as a
protocol object. For other lines, `open` generates an ID and sends a `message`
to the client's selected Session. To send ordinary text beginning with `{`, put
it in a `message` object's `text` field.

Message text is limited to 65,536 UTF-8 bytes, independently of the enclosing
JSON line limit. At EOF, `open` waits for matching receipts, query responses, or
problems for sent requests. It then disconnects. It neither waits for execution
to finish nor stops the executor.

Each application data store has one executor. TUI and script clients share it
through the Unix domain socket at `clients.socket`, under the selected
application data directory. Local clients connect to the ready executor or start
it automatically when none is available. The socket accepts several clients,
bounded by `limits.max_clients`. `open` is a stdio JSON Lines client that
connects to this same executor. `serve` remains the explicit foreground host for
persistent use.

The exclusive store lock coordinates startup. A candidate host acquires the lock
before opening the store or changing the socket. The lock owner removes a stale
socket, initializes the store, completes recovery, and then reports readiness.

A candidate that loses the lock exits. Its client waits for the owner to become
ready, then connects to it. If readiness does not occur within the startup
limit, clients report a problem. They never start a second executor. Socket
filesystem permissions are the only authorization boundary. The same authority
protects the store.

## Local connection handshake

Before sending requests, the client initializes each local socket connection
once with its working directory. Both the TUI and `open` use their own
invocation directory:

```json
{"kind":"initialize","id":"client-ready-1","workdir":"/work/project"}
```

The executor replies with `{"kind":"ready","id":"client-ready-1","items":[]}`.
This sets the connection's default directory for new Sessions. It neither admits
an Input nor changes a Session. An explicit `message.workdir` overrides the
default only when that selector creates a new Session.

Existing Sessions keep their saved binding. Redelivery preserves the original
request identity and record, regardless of the reconnecting client's directory.
Clients that connect to the raw socket without `initialize` can create a Session
by providing `message.workdir`.

The local channel and its Session selectors outlive individual connections. Live
notifications go to connected local clients. Receipts and query responses return
only to the requesting connection. A reply remains in history even with no
client connected. Each connection has a bounded output queue.

If a client is too slow, the host disconnects it instead of blocking scheduling.
Disconnecting never cancels admitted work or affects another client. Reconnect
uses Session snapshots and `recall`, not replay of provisional deltas or
automatic resending of actions.

If a message or control receipt is missing, the client reports unknown
admission. It does not retry the request automatically. A caller can explicitly
redeliver the same request identity. This returns the original receipt without
applying the request again.

Metadata edits such as renaming return a query response instead of a durable
admission receipt. If that response is lost, read the current state before
submitting another edit.

With idle exit enabled, the executor exits only when both conditions apply:

- No local clients are connected.
- The store has no runnable work, running work, future retries, timers, or
  deferred work that still requires execution.

Paused, blocked, and
user-waiting Sessions alone do not keep it alive. A configured HTTP listener or
explicit persistent hosting keeps the executor alive without local clients.
An HTTP event stream ending does not cancel work.

If execution exits unexpectedly, the host stops accepting requests and waits for
active connections to end. The host reports scheduler failure as a host failure.
The listener does not remain available without a running executor. The host
waits for execution cleanup before closing the store and adapters.

## Inbound objects

| kind | fields | effect |
|---|---|---|
| `initialize` | `id`, `workdir` | once per local socket connection, sets its default directory; HTTP rejects it |
| `message` | `id`, exactly one of root `session` selector or existing `session_id`, `text`; optional `workdir`, `model`, `reasoning_effort`, `attachments`, `captures`, `context_only`, `capture` | admits a message on the selected Session |
| `control` | `id`, `session` or `call`, `control`, control-specific fields | admits a control Input: `pause`, `resume`, `cancel`, `close`, `compact`, `goal`, `budget`, `bind` on a Session; `resolve` on a Call |
| `sessions` | `id`, optional `include_ended`, `attention_only`, `session_id`, `query`, `directory`, `state`, `cursor`, `page_size` | pages accessible roots and children, including ended Sessions when requested |
| `rename` | `id`, `session_id`, `title` | saves the accessible Session's display title without changing its identity or conversation |
| `recall` | `id`, `session`, filters, page token; or `view: "conversation"` with an explicit Session ID | searches history and content or pages neutral conversation items |
| `workspace` | `id`, `operation`, `session_id` or draft `workdir`, operation fields | browses or captures authorized workspace content, and explicitly creates a directory |
| `settings` | `id`, `operation`, operation fields | discovers saved and effective settings or edits saved defaults |

Every request `id` must contain at least one non-whitespace character. It must
fit within 256 UTF-8 bytes. A message's `session` selector or `session_id` has
the same bounds. The decoder rejects duplicate top-level JSON properties. It
also rejects unknown fields in `initialize`, `message`, `sessions`, and
`rename`. The owning operation validates other request bodies.

Optional `capture` metadata must be a JSON object whose serialized text fits
within 16,384 UTF-8 bytes. The decoder accepts it only with `context_only:
true`. These bounds apply in addition to the message and JSON Lines limits.

Settings `get` accepts an optional absolute `workdir` for a local operator. Its
`project` result contains that directory and the combined model and reasoning
defaults. `saved` and `effective` describe user-level settings. Editing defaults
writes user configuration.

When a draft's directory changes, the terminal refreshes its project defaults.
It preserves explicit choices and ignores replies for obsolete directory
queries. Only explicit draft choices enter the first message; the backend
resolves other defaults at admission.

A new selector creates a root Session in the explicit `message.workdir`, or
otherwise the connection's initialized working directory. A raw socket client
that skips initialization must provide `workdir` when creating a Session. When
`tools.local` is enabled, the resulting directory must lie under its configured
`tools.local.root`.

Each attachment is an explicit local upload. The adapter resolves its path
against the Session's working directory. Before acknowledging admission, the
adapter saves the complete file. Redelivery returns the receipt without
rereading the file. Images become media; other files become references.
Uploading a file grants access to those bytes, not to its directory.

HTTP requests cannot supply local paths.

`message.session_id` addresses only an existing authorized Session, including a
child. It never creates a root. The adapter refuses messages to ended Sessions.
`model`, `reasoning_effort`, and `workdir` apply only to a new root selector.
Its first message and binding commit together.

`context_only: true` stores text and the optional `capture` metadata as sourced
context for the next model request. It does not make the Session runnable. The
user shell uses this form with command, directory, exit code, interruption, and
truncation metadata.

`captures` lists opaque tokens returned by `workspace` capture. Admission uses
the retained bytes without reopening the source. A matching redelivery finds its
committed receipt before redeeming tokens.

The host retains at most 128 capture grants totaling 64 MiB. When issuing a new
grant, it evicts the oldest grants as needed. A token that was evicted or lost
across backend restart must be captured again before admission.

`sessions` returns `{entries,cursor}`. Each entry is a Session snapshot with its
identity, selector, parent identity, state, binding, goal, budget and active
Call summary, plus `activity`, `priority`, and `last_activity`. Activity names
the current work or reason for attention. Priority is 0 for attention, 1 for
active or ready work, and 2 for recent idle or ended Sessions. `last_activity`
is the latest history position in that Session. The list sorts by priority and
then recent activity.

`page_size` is 1–100, default 30. The opaque cursor excludes Sessions created
after the first page and binds the principal and filters. If an existing result
changes while paging, the backend asks the client to refresh the list.

`query` matches a Session ID, selector, title, or message preview. `directory`
matches the saved working directory and `state` matches the derived Session
state. `include_ended` defaults to false. An optional `session_id` restricts
this same query to one exact authorized Session.

Selecting a retained Session whose snapshot is not cached requests that identity
with `include_ended: true` before using its directory, goal, budget or access
metadata. The result remains an `entries` page with the request ID. An
inaccessible or missing identity returns no entry. A malformed identity is a
query failure.

Missing metadata means unavailable metadata, not a local draft. The client must
not substitute its own working directory. Late query replies cannot replace a
newer live Session snapshot. The history response's `snapshot` is a history
watermark, not Session metadata.

`attention_only: true` filters across the complete authorized result set before
paging. A Session needs attention when it has blocked Calls, is paused, or has a
recorded waiting goal. These conditions also receive priority 0. A waiting goal
can belong to an otherwise idle Session. Ended Sessions retain attention only
for unresolved blocked Calls when `include_ended` permits them. The activity
names the recorded condition.

This filter combines with the other filters and is part of cursor identity.
Parent row summaries can identify an affected child. Counts include each
affected Session once.

Local admission failures and client warnings have separate recovery paths. The
server does not infer them from this query.

`recall` with `view: "conversation"` requires the exact `session_id` (or an
exact Session ID in `session`). It returns `{snapshot,entries,cursor}` in
latest-first order. `page_size` is 1–32, default 20.

`cursor` requests older records under the original snapshot. `around` anchors
the first page at a retained record ID or display ID. `query` searches retained
records. `record` selects an Input, Call, or Attempt ID. It also includes
records owned by a selected Call. Cursors are bound to the Session and filters.

Each entry has these fields:

| purpose | fields |
|---|---|
| identity and position | `id`, `session`, `sequence`, `record`, `recorded_at_ms` |
| presentation and state | `kind`, `label`, `text`, `state`, `availability` |
| execution identity | `call`, `turn`, `attempt` |
| source identity | `source`, `principal`, `channel` |
| content and details | `parts`, `part_count`, `arguments`, `metadata` |

`record` is the exact stored identity. Parts expose exact inline text or a
content digest, media type, byte length, and preview. Read referenced bytes with
`recall` content scope. Clients never decode serialized Core records.

User items use `input:<Input ID>`. Tool items use `call:<Call ID>`. A completed
tool Attempt updates that same tool item with its result and state, even when
the original Call lies on an older page.

A responding model Attempt joins its complete text parts into
`stream:<turn>:<attempt>`, matching live deltas and reply events. Its retained
visible reasoning summary uses the same ID with `:reasoning`. Failed or
cancelled provisional streams remain client-local `Interrupted` items.

If serialized output would exceed the client line limit, the host reduces the
page's record count. The returned cursor starts after the last emitted record. A
single oversized record has `availability: "chunked"` and marked, bounded
previews rather than silently lost text.

Read its exact UTF-8 text with `recall` view `record_text`, `session_id`, the
entry's raw `record`, and `field` (`text`, `arguments`, or `part:<index>`).
Optional `entry` selects a reasoning display entry from its Attempt.

`offset` and `maximum_bytes` request a chunk. `maximum_bytes` defaults to 16,384
and accepts values from 1 through 16,384. If the first UTF-8 character needs
more bytes, the response includes that whole character, up to four bytes. The
response gives `entry`, `field`, `range_start`, `range_end`, `total_bytes`,
`complete`, and `text`.

Continue from `range_end`, which always falls on a UTF-8 boundary. Text reads
resolve retained text references under the same Session authority instead of
returning their previews. An offset inside a UTF-8 character fails. Unavailable
content or non-text media fails explicitly.

For a referenced part, use `recall` view `content_bytes` with the exact
`session_id` and its `digest`. Optional fields are `offset` and `maximum_bytes`,
which accepts at most 16,384. The host checks that this Session has access to
the retained digest before reading it. The result contains `media_type`,
`byte_length`, byte range, `complete`, and exact `base64`. If the isolated byte
range is valid UTF-8, the result also contains `text`.

Continue from `range_end`. If text characters cross chunk boundaries, decode the
accumulated bytes.

`workspace` operations are `list`, `search`, `preview`, `git_status`,
`git_diff`, `mkdir`, and `capture`. A draft uses an explicit absolute `workdir`;
an existing Session uses `session_id`.

`preview` accepts an optional 1-based `line` instead of byte `offset`. If it
resolves the line, its response includes `line_start`. A bounded direct scan
finds the byte position or reports that the line is beyond the file or the scan
limit.

File capture accepts a `path`, optional `offset`, `maximum_bytes`, and
`expected_version`. Text capture accepts exact `text` and `source`. The source
requires `kind` (`message`, `log`, `diff`, or `text`) and `id`. It can also
include `version`, `path`, and range. For a diff, `base` and `target` are
required. These forms are mutually exclusive.

Capture returns a retained digest, byte length, source metadata and version,
plus a host-issued `token`. Capture responses also include a bounded `preview`,
`preview_truncated`, and `preview_unavailable` from the retained bytes. Opening
a captured reference does not read its source path again.

For user-provided text, `source_verified` is false. This capture remains
available when local file tools are disabled.

`mkdir` returns its path and whether it created the directory. Retrying after a
lost response does not create another directory. Every missing ancestor it
creates must also be within write scope. Workspace and settings operations
require a local operator.

`git_status` accepts optional `path`, `page_size` (1–128), and opaque `cursor`.
It returns structured `entries`, `total_entries`, `source_version`, `cursor`,
and `complete`. Each page stays within its serialized size bound. If the status
snapshot changes, an old cursor fails explicitly.

`git_diff` requires a file `path` and accepts `staged`, byte `offset`,
`maximum_bytes` (up to 262,144), and `expected_version`. It returns
`comparison`, `diff`, `range_start`, `range_end`, `total_bytes`,
`source_version`, and `complete`. Continue at `range_end` with the returned
version. If the diff changes, the query fails instead of mixing versions. Each
diff page ends at a UTF-8 boundary. Git source output over the process's 1 MiB
capture ceiling reports an explicit error.

Git queries use a temporary, controlled metadata directory with the repository's
read-only index and objects. They do not run repository-configured filters,
filesystem monitors, text converters, or external diff commands, and do not
inspect submodule working trees. Results can therefore differ from a Git CLI
configured with those features. Repository and user ignore patterns still apply.

`settings` `get` returns a configuration version, saved and effective provider
values, model and reasoning choices, local-file settings, and whether restart is
needed. `set_defaults` accepts `values` and `expected_version` to change one or
more saved fields together. The version check prevents a blind retry from
overwriting a newer edit. After an uncertain response, refresh settings. Saved
defaults take effect on backend restart. A Session's current binding still uses
`bind`.

`capabilities` inspects the selected Session's activated tools and access
through the local-only [capability inspection
query](#capability-inspection-query).

A `goal` control sets or revises `objective`. It accepts optional `requirements`
and `deadline`. Requirements are configured check names. The deadline is an ISO
8601 UTC instant ending in `Z`. The control replaces the definition. Omitted
requirements become empty; an omitted deadline becomes absent.

An editor must send the complete intended definition on revision. Use `clear:
true` without those fields to clear automatic continuation under
[Goals](../ARCHITECTURE.md#goals).

A `bind` control changes only the supplied fields: `model`, `reasoning_effort`,
`workdir`, `tools`, `read_scope`, and `write_scope`. Omitted fields retain their
values. `reasoning_effort: null` clears that override. Scope arrays replace the
corresponding scope. Changing `workdir` alone does not grant file access. The
resulting binding must fit configured authority.

The tool selection remains saved when scope narrows; only tools available under
the current scope are offered or executed. While a model request runs, the
backend refuses this control. Retrying an accepted request returns its original
receipt without reapplying it over later changes.

Controls and `recall` may use a selector or a Session identity.

A plain message can steer ongoing work without creating a goal or interrupting
the current model request. Use `cancel` to stop work.

A **selector** is a client-chosen string that names one root Session on this
channel. The adapter records the mapping with the first Input, so a later
message with the same selector joins the same Session. A client learns the
Session identity from the first `session` object it receives for it.

Every request has a client-generated `id`. For messages and controls, admission
uses it as a stable Input identity within the principal and channel. Repeating
the same request returns its original `accepted` receipt without applying it
again, including after reconnect or restart. The backend rejects reuse of that
identity with a different target, kind, or content. When converting a plain-text
stdin line into a `message`, `open` assigns the ID. The executor never invents
an ID for a client request.

Every inbound object follows the same bounds and admission rules as any other
adapter. Admission returns `accepted` only after commit. Rejection returns
`problem`, with the request `id` if the decoder can recover it. Query responses
echo their request `id`. Neither acceptance nor a successful socket write proves
that a message has reached the model or that execution has finished.

## Outbound objects

Every outbound object carries `kind` and, where it concerns a Session,
`session`. An object that reports a record carries `sequence`, the record's
`position`.

| kind | when | fields |
|---|---|---|
| `ready` | an `initialize` request succeeds | `id`, `items` |
| `accepted` | a message or control Input commits, or the same request is redelivered | `id`, `input`, `sequence` |
| `reply` | a model reply Call is delivered | `call`, `sequence`, `text`; originating `turn` and `attempt` for model text |
| `goal` | a goal changes state | `sequence`, `revision`, `state`, `objective`, `requirements`, `reason`, `versions`, `evidence`, `waiting_for`, optional `deadline` |
| `call` | a Call changes state | `call`, `target`, `state`, `sequence`, `attempt` when reporting an Attempt, state-specific details below |
| `session` | a Session's state or display name changes, and once on connect for every Session that has not ended | `state`, `selector`, `title`, `preview`, `parent`, `goal`, `binding`, `budget_owner`, `budget_limit`, `balance`, `tokens_charged`, `blocked_calls`, `running_calls`, `context` |
| `delta` | the running turn streams text or a reasoning summary | `turn`, `attempt`, `content_kind` of `text` or `reasoning`, `text`; no `sequence` |
| `problem` | an inbound object is rejected or a client-visible failure occurs | `text`, optional `id` |
| `sessions`, `recall`, `workspace`, `settings`, `renamed` | a request is answered | `id` and the requested result under `items` |

For `call`, `sequence` identifies the Attempt or control that changed its state.
Running adds an `arguments` preview. Settling adds a `result` preview or
`problem`. Waiting to retry adds `retry_at`. Previews stay within the content
preview limit.

A Session's `context` contains `estimated_tokens` and `window_tokens`. The
estimate describes the latest prepared request, including while the Session is
idle. It is not a fresh estimate of all pending input. It is null before
preparation or after the preparation's binding, presentation, or cancellation
boundary becomes stale. Reading a snapshot never reads instruction or notes
files, starts a request, or records a presentation. Changes to the estimate also
publish a Session snapshot.

`binding` exposes the current model, reasoning effort, working directory, tools,
and read/write scopes.

`budget_owner` names the root Session whose budget applies. `budget_limit` is
its configured total token limit, or null without a limit. Without a limit,
`balance` is also null. Otherwise, `balance` gives the remaining amount, clamped
at zero. `tokens_charged` includes reservations whose usage is not yet known.

Descendant snapshots report the same root owner, limit, aggregate charge and
balance, not independent child allocations. Missing budget metadata is
unavailable rather than inferred from charges and balance.

`reply` carries model text. `goal` carries recorded goal state. A client can
present them together, but must not infer goal success from text alone.

A `delta` is presentation, not a record. It carries the text of a running turn
Attempt as the adapter streams it. The committed reply supersedes the matching
Attempt's provisional text. Clients keep streams separate by Session, turn, and
Attempt. Clients ignore late deltas from ended Attempts. A retry starts a new
stream, never appending to its predecessor.

A new live conversation entry appends to the displayed order. Further deltas,
delivery confirmation, and retained history update that entry in place by
identity; record sequence numbers do not move entries already presented. History
pages insert previously unseen records around the existing entries without
changing their relative order. When first opening retained history, show an
Attempt's reasoning summary before its answer at the same record position. This
retained grouping does not reconstruct the arrival timing of individual deltas.

Live fragments have no retained position. Reply receipts order and deduplicate
delivery parts using their own Call positions; those positions do not belong to
the model Attempt. Retained history replaces the matching provisional entry
regardless of the delivery position, while keeping exact content already read
from that same record.

Compare positions only between recorded versions of the same entry. Merge each
history page as a batch, retaining the newest version of duplicate IDs before
inserting new display entries. Bind exact-content reads to both the source
record and the display identity. A late read from an earlier tool Attempt cannot
overwrite the current result in that display entry.

When a turn is cancelled, fails, or blocks, freeze the displayed text as
`Interrupted`. Use the reason from its `call` event. It remains readable and
copyable in that client, but is not a committed reply or model history. Runtime
does not retain or replay these fragments or treat them as authority.
Reconnecting preserves locally held fragments without duplicating later
committed replies. A new client cannot reconstruct these fragments from history.

A `reasoning` delta carries the provider's reasoning summary where the dialect
offers one. It is provisional under the same Attempt lifecycle. The [confirmed
summary](providers.md#visible-reasoning) is available through `recall` after
reconnect, subject to retention. Replace provisional content with that recorded
summary instead of appending a duplicate. Do not expose opaque replay data as
reasoning text.

`call` objects cover every Call target: tools, `reply`, `delegate`, `check`,
`timer`, turns, compaction, and goal decisions. A child Session starting or
reporting is visible through its parent's `delegate` Call and through the
child's own `session` and `goal` objects. Progress retains its source Session.

On connect, the server sends one `session` object per unended Session, roots and
children alike, then streams changes. Older facts are read through `recall`; a
connection does not replay history.

Notifications can arrive out of order as concurrent work completes. Compare
recorded facts by `position`, not delivery order. Ignore older Call snapshots.
Repeated receipts and queries may refer to older records. Streamed deltas have
no position and appear as they arrive. Each object is flushed.

## Principal

[Architecture](../ARCHITECTURE.md#records) distinguishes request identity
(principal) from the operator's management role. Local clients act as the
operator, with authority for every control. They create Sessions attributed to
that operator. Remote requests use `inputs.http`, which maps a token to a
principal without granting operator authority. Configuration and filesystem
permissions establish these identities; request text cannot.

## HTTP input

When configured, the executor accepts authenticated HTTP requests. Bearer tokens
map to fixed principals on the `http` channel. A request cannot choose its
principal or gain operator authority. The principal can use configured tools and
controls on its own Sessions; it cannot inspect another principal's history or
name local files as attachments.

`POST /request` accepts one protocol object and returns its receipt, query
response, or problem as JSON. A receipt confirms durable admission, not
execution completion. HTTP 401 means authentication failed. HTTP 400 rejects
malformed bodies; HTTP 413 rejects oversized bodies. Accepted protocol requests
use HTTP 200, including a protocol `problem` that refuses an action.

`GET /events` streams the principal's Session snapshots followed by live
notifications as newline-delimited JSON. Ignore blank lines. Each connection
ends after 25 seconds. Reconnect for current snapshots. Use `recall` to read
missed committed history.

Streams are bounded and do not keep execution alive or cancel it when
disconnected. Both endpoints count against the HTTP connection limit. The local
socket keeps its own limit.

See [HTTP configuration](layout-and-config.md#http-input) for credentials and
listener setup.

## Capability inspection query

`settings` with `operation: "capabilities"` is a local-operator, read-only query
for an existing authorized `session_id`. It returns a bounded snapshot of the
effective binding, activated catalog and available-tool checks. The existing
configuration `get` remains the source for saved defaults. A draft uses those
defaults until it has an admitted Session. This query never creates a Session.

The request accepts `query`, `page_size` (1–100, default 30), and an opaque
`cursor`. The response identifies `session_id`, a snapshot version, the
effective binding, entries, and the next cursor. Each entry has a stable
identity, kind (`tool`, `skill`, or `mcp`), name, and description. It includes
the source when known. It also reports availability or activation state with a
bounded reason.

Tool entries also identify their retained contract key and whether the binding
selects them. Full schemas, credentials, environment values, and arbitrary
configuration payloads are excluded. Source descriptions follow the same
sanitization rules as configuration output.

App converts host activation records into client entries. It uses the same
availability checks as publication and execution. The terminal does not repeat
those checks.

Pagination binds the principal, Session, binding/catalog snapshot, availability
projection, and query. Include availability and activation results in the
version. Filesystem permission changes can change availability without changing
the binding or catalog. A changed projection requires refresh instead of mixing
pages.

Each response obeys the protocol output bound. It marks descriptions that it
shortens. A failed query remains a failure, not an empty or fully available
list. Availability is observational and never authorizes a subsequent Call.
