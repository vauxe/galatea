# Client protocol

This document defines HTTP requests, JSON responses, and the NDJSON event stream for all clients.
Use it to connect a script or another client. It covers request validation,
admission receipts, history queries, and connection lifecycle.

The protocol is a design contract. [Implementation status](status.md) records
current support and verification. [Terminal client](terminal-client.md) defines
terminal interactions. [Client architecture](client-architecture.md) defines
implementation boundaries. [Client acceptance](client-acceptance.md) defines
acceptance requirements.

## One protocol

A **client** is a program that sends requests and receives responses and events.
TUI and local scripts act for one user through the same loopback HTTP endpoints.
All clients share access to that user's Sessions. [Local access](#local-access) protects the backend.
HTTP responses acknowledge independent requests. The event stream carries ongoing output and state changes.

The local interfaces serve two uses:

| command | responsibility |
|---|---|
| `galatea` | Provide terminal editing, navigation, and rendering. |
| `galatea open` | Exchange one or more requests and backend notifications through standard input and output. |

`galatea serve` runs the backend explicitly.
The terminal and script interfaces share endpoint discovery, HTTP requests, authentication, and event subscription.
[Client architecture](client-architecture.md#shared-communication) defines their responsibilities.

Messages have three roles:

| role | meaning |
|---|---|
| request | Ask the backend to accept a message, perform a query, or apply a control. |
| response | Return a receipt, query result, or problem for the matching request `id`. |
| event | Report Session state, provisional output, or committed results independently of a pending request. |

Responses and events use the notification types defined under [Outbound objects](#outbound-objects).
A receipt confirms durable admission. Task progress and completion require execution evidence.
A response completes a pending request only when its type and `id` match.

Protocol owns the shared `SessionsQuery`, `HistoryItem`, and `HistoryPart` wire
contracts. App converts retained records into these types. Tui converts them
into presentation state. Operation-specific workspace payloads and history
metadata remain JSON values.
Protocol decodes operation identities into shared types. Control, rename, and fixed history-read requests also carry typed arguments.
Other arguments remain JSON values validated by the owning handler.
`HistoryRead` carries conversation queries, content byte ranges, or record text ranges.
Its decoder validates range bounds and preserves 64-bit offsets before backend dispatch.
The encoder supplies `kind`, `id`, and the operation field from the typed request.
The decoder removes these fields from the argument object.
`RenameRequest` carries the Session ID and title.

The protocol uses UTF-8 JSON.
Each HTTP request or response contains one object. Each NDJSON event line contains one object.
The size limit is 1 MiB per request, response, or event line.
The backend replaces an oversized outbound object with a `problem`.

[HTTP input](#http-input) defines both endpoints.
NDJSON reuses the existing notification objects and line framing.

`open` accepts protocol objects on stdin and writes responses and events as JSON Lines to stdout.
The script interface merges HTTP responses and subscribed events into this output.
Events can arrive between responses. Scripts select responses by type and request `id`.
Local process diagnostics use stderr.
If stdout fails, `open` cancels pending client I/O and exits with that error.

If the first non-whitespace character is `{`, `open` decodes the line as a
protocol object. For other lines, `open` generates an ID and sends a `message`
to the client's selected Session. To send ordinary text beginning with `{`, put
it in a `message` object's `text` field.

Message text is limited to 65,536 UTF-8 bytes, independently of the enclosing JSON line limit.

One input line uses the same processing and output rules as several lines.
At EOF, `open` waits for matching receipts, query responses, or problems for sent requests, within a bounded deadline.
It then disconnects while admitted work continues in the backend.
If the connection closes or the deadline expires first, unresolved admissions remain unknown.
The client reports failure without automatically resending those requests.

To observe execution, a script keeps input open and reads events, or reconnects to query retained state.

## Startup and reconnect

Each application data store has one executor.
Local clients discover its loopback HTTP endpoint from an owner-private record in the application directory.
Each backend instance generates a fresh local access key.
The record identifies that instance, its loopback endpoint, and its access key.

Only the store-lock owner can publish or remove its record.
It publishes after recovery and listener readiness, using an atomic replacement.
Clients accept discovery only from the selected private application directory and only for loopback endpoints.
File access restrictions protect the record, access key, and store.

If no ready local executor exists, the client starts a candidate process.
The candidate acquires the store lock before opening the store or replacing stale discovery data.
A candidate that loses the lock waits for the owner.
Clients verify readiness through an authenticated, read-only request within the startup deadline.
They refresh discovery after failure without sending credentials to another host or following redirects.

HTTP connections carry no working-directory defaults.
For local Session creation, clients explicitly supply their selected directory in `message.workdir`.
They prepare this field before sending the request or saving it for redelivery.
Existing Sessions retain their binding; redelivery retains the original request content.

Each event stream has a bounded output queue.
If a client is too slow, the host closes that stream instead of blocking scheduling.
A stream closing leaves admitted work running.
Clients reconnect for Session snapshots and use `recall` for committed history.
They refresh cached Sessions with `include_ended: true` to recover closures missed during disconnection.
Provisional deltas are not replayed, and reconnection never automatically resends actions.

If a message or control receipt is missing, the client reports unknown
admission. It does not retry the request automatically. A caller can explicitly
redeliver the same request identity. This returns the original receipt without
applying the request again.

Metadata edits such as renaming return a query response instead of a durable
admission receipt. If that response is lost, read the current state before
submitting another edit.

With idle exit enabled, the executor exits after both conditions remain true for one second:

- No HTTP request or event stream is active.
- The store has no runnable work, running work, future retries, timers, or deferred work that still requires execution.

Paused, blocked, and user-waiting Sessions alone do not keep it alive.
Idle pooled connections do not count as active clients.
Explicit persistent hosting disables idle exit; an HTTP listener alone does not.
If idle shutdown overlaps reconnection, local clients repeat discovery and startup.

If execution exits unexpectedly, the host stops accepting requests and waits for
active connections to end. The host reports scheduler failure as a host failure.
The listener does not remain available without a running executor. The host
waits for execution cleanup before closing the store and adapters.

## Inbound objects

| kind | fields | effect |
|---|---|---|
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
also rejects unknown fields in `message`, `sessions`, and
`rename`. Unknown or malformed operation names fail decoding. The owning operation validates its data fields.

Optional `capture` metadata must be a JSON object whose serialized text fits
within 16,384 UTF-8 bytes. The decoder accepts it only with `context_only:
true`. These bounds apply in addition to the message and JSON Lines limits.

Settings `get` accepts an optional absolute `workdir`. Its
`project` result contains that directory and the combined model and reasoning
defaults. `saved` and `effective` describe user-level settings. Editing defaults
writes user configuration.

When a draft's directory changes, the terminal refreshes its project defaults.
It preserves explicit choices and ignores replies for obsolete directory
queries. Only explicit draft choices enter the first message; the backend
resolves other defaults at admission.

A request that creates a root Session must supply an absolute `message.workdir`.
The directory must already exist on the backend host. Creation uses workspace `mkdir`.

TUI and plain-text `open` input use their selected local working directory for a new conversation.
JSONL callers supply `workdir` when creating a root Session.
`open` preserves these structured requests, including their directory and request identity.
When `tools.local` is enabled, the directory must lie under its configured `tools.local.root`.

Each attachment is an explicit local upload. The adapter resolves its path
against the Session's working directory. Before acknowledging admission, the
adapter saves the complete file. Redelivery returns the receipt without
rereading the file. Images become media; other files become references.
Uploading a file grants access to those bytes, not to its directory.

Before reading an attachment, the adapter checks its length against the remaining shared byte limit.
It also enforces that limit while reading.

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

`sessions` returns `{entries,cursor}`. Each entry is a Session snapshot.
It contains identity, selector, parent identity, state, binding, goal, budget, and an active Call summary.
Queries and events share the snapshot versions defined under [Outbound objects](#outbound-objects).
It also contains `activity`, `priority`, and `last_activity`.

Activity names
the current work or reason for attention. Priority is 0 for attention, 1 for
active or ready work, and 2 for recent idle or ended Sessions. `last_activity`
is the latest history position in that Session. The list sorts by priority and
then recent activity.

`page_size` is 1–100, default 30. The opaque cursor excludes Sessions created
after the first page and binds the source identity and filters. If an existing result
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
tool Attempt updates that same tool item with its result and state.
This also applies when the original Call lies on an older page.

A responding model Attempt joins its complete text parts into
`stream:<turn>:<attempt>`, matching live deltas and reply events. Its retained
visible reasoning summary uses the same ID with `:reasoning`. Failed or
cancelled provisional streams remain client-local `Interrupted` items.

If serialized output would exceed the client line limit, the host reduces the
page's record count within the captured snapshot. An anchored first page keeps records around its requested position.
The returned cursor starts after the last emitted record. A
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
the retained digest before reading it. The result contains `digest`, `media_type`,
`byte_length`, byte range, `complete`, and exact `base64`. If the isolated byte
range is valid UTF-8, the result also contains `text`.

Continue from `range_end`. If text characters cross chunk boundaries, decode the
accumulated bytes.

Retained text and content responses require all identity, range, length, completeness, and payload fields defined above.
Clients reject duplicate fields, incorrect types, inconsistent ranges, and payload lengths that disagree with their ranges.
When content includes `text`, its UTF-8 bytes must match `base64`.
A malformed response preserves the existing preview and cannot complete a copy operation.

`workspace` operations are `list`, `search`, `preview`, `git_status`,
`git_diff`, `mkdir`, and `capture`. A draft uses an explicit absolute `workdir`;
an existing Session uses `session_id`.
Clients validate required response fields, types, and duplicate properties before updating workspace state.

`list` returns `path`, `items`, `repository`, `cursor`, and `complete`.
Each item includes `name`, `path`, `directory`, `link`, and optional Git status under `git`.
The returned path must match the requested directory.
Directory continuations must match the cursor of the accepted page.
For directory and Git pages, `complete` means that no cursor remains.
Incomplete pages must contain entries.

`search` returns `hits`, `continuation`, `complete`, and counts for excluded entries, links, binary files, and oversized files.
Each hit includes `path`, `kind`, optional `line`, `column`, and `preview`, plus `preview_truncated`.
Search `complete` means that no content was skipped. It does not indicate pagination exhaustion.

`preview` accepts an optional 1-based `line` instead of byte `offset`. If it
resolves the line, its response includes `line_start`. A bounded direct scan
finds the byte position or reports that the line is beyond the file or the scan
limit.

For UTF-8 previews, an offset inside a character advances to the next character boundary.
The page ends before an incomplete character and returns its actual byte range and digest.
Continue from `range_end`. Capture the returned range with its `source_version`.
If the range cannot hold a complete character, the preview fails.
Invalid UTF-8 within the range or at EOF remains unavailable as text.

Preview responses require `path`, `source_version`, `media_type`, `file_byte_length`, `range_start`, `range_end`, `complete`, and `text`.
Only unavailable text uses `null`; an empty text range uses an empty string.
Clients validate required fields, types, duplicate properties, byte lengths, and completeness before accepting previews or diffs.
They also check the requested file, byte limit, offset or line, and diff comparison.
Diff continuations must match the displayed source version, total length, and next offset.
Invalid responses fail their requests and preserve previously loaded content.

File capture accepts a `path`, optional `offset`, `maximum_bytes`, and
`expected_version`. Text capture accepts exact `text` and `source`. The source
requires `kind` (`message`, `log`, `diff`, or `text`) and `id`. It can also
include `version`, `path`, and range. For a diff, `base` and `target` are
required. These forms are mutually exclusive.

Capture returns a retained digest, byte length, source metadata and version,
plus a host-issued `token`. Capture responses also include a bounded `preview`,
`preview_truncated`, and `preview_unavailable` from the retained bytes. Opening
a captured reference does not read its source path again.

Clients require a token, digest, media type, byte length, preview availability, source metadata, and source verification status.
File responses must match the requested path, offset, byte limit, and expected version.
Text responses must match the supplied source and text byte count.
Invalid capture responses fail without adding a reference or changing the draft.

For user-provided text, `source_verified` is false. This capture remains
available when local file tools are disabled.

`mkdir` returns its path and whether it created the directory. Retrying after a
lost response does not create another directory. Every missing ancestor it
creates must also be within write scope. Workspace operations enforce the selected directory and Session scopes.
Settings operations remain under the user's control.

`git_status` accepts optional `path`, `page_size` (1–128), and opaque `cursor`.
It returns structured `entries`, `total_entries`, `source_version`, `cursor`,
and `complete`. Each page stays within its serialized size bound. If the status
snapshot changes, an old cursor fails explicitly.
Before appending, clients require the same repository, source version, total count, and requested cursor as the accepted page.
Continuations cannot repeat accepted entries. The final accumulated count must equal `total_entries`.

`git_diff` requires a file `path` and accepts `staged`, byte `offset`,
`maximum_bytes` (up to 262,144), and `expected_version`. It returns
`comparison`, `diff`, `range_start`, `range_end`, `total_bytes`,
`source_version`, and `complete`. Continue at `range_end` with the returned
version. If the diff changes, the query fails instead of mixing versions. Each
diff page ends at a UTF-8 boundary. Git source output over the process's 1 MiB
capture ceiling reports an explicit error.

Git queries use a temporary, controlled metadata directory with the repository's
read-only index and objects. They do not run repository-configured filters,
filesystem monitors, text converters, or external diff commands.
They do not inspect submodule working trees. Results can therefore differ from a Git CLI
configured with those features. Repository and user ignore patterns still apply.

`settings` `get` returns the configuration version and saved and effective provider values.
It also returns model and reasoning choices, local-file settings, and whether restart is needed.

`set_defaults` accepts `values` and `expected_version` to change one or
more saved fields together. The version check prevents a blind retry from
overwriting a newer edit. After an uncertain response, refresh settings. Saved
defaults take effect on backend restart. A Session's current binding still uses
`bind`.

`capabilities` inspects the selected Session's activated tools and access
through the local-only [capability inspection
query](#capability-inspection-query).

A `goal` control requires `expected_revision`, the goal revision read by the client.
Use `0` only when the Session has no goal record.
Runtime compares this revision and updates the goal in one transaction.
A mismatch rejects the request without changing the goal or admitting an Input.
The revision condition forms part of the request identity.
An identical redelivery returns its original receipt before the revision check.
Clearing or cancelling an open goal advances its revision.

The control sets or revises `objective`. It accepts optional `requirements`
and `deadline`. Requirements are configured check names. The deadline follows the
[shared UTC time format](tool-interface.md#built-in-tools). The control replaces the definition. Omitted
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

A `resolve` control names a blocked `call`, a `resolution`, and nonempty evidence in `text`.
The resolution is `retry`, `returned`, or `failed`.
For a returned check result, include a `check` object with `requirement`, `verdict`, and optional `version`.
The verdict is `pass`, `fail`, or `unknown`. A passing verdict requires the checked input's SHA-256 digest in `version`.
The `text` field carries the observed details. Runtime validates the requirement against the admitted Call and configured checks.
Other resolutions reject `check` fields. Ordinary tool results omit `check`.

```json
{"kind":"control","id":"resolve-1","control":"resolve","call":"call_<digest>","resolution":"returned","text":"The check could not observe the final output.","check":{"requirement":"tests","verdict":"unknown"}}
```

Controls decode into shared operation types before App admission.
Malformed or unknown control fields produce a correlated request error.
Storage failures end the backend and stop scheduling, including failures discovered by a client request.

Controls and `recall` may use a selector or a Session identity.

A plain message can steer ongoing work without creating a goal or interrupting
the current model request. Use `cancel` to stop work.

A **selector** is a client-chosen string that names one root Session on this
channel. The adapter records the mapping with the first Input.
A later message with the same selector joins the same Session. A client learns the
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
echo their request `id`. Neither acceptance nor a successful HTTP write proves
that a message has reached the model or that execution has finished.

## Outbound objects

Every outbound object carries `kind`. Session events carry `session`; correlated failures use their request's owner.
An object that reports a record carries `sequence`, the record's `position`.

| kind | when | fields |
|---|---|---|
| `accepted` | a message or control Input commits, or the same request is redelivered | `id`, `input`, `sequence` |
| `control` | a context pause or oversized-input refusal commits | `input`, `sequence`, `text` |
| `reply` | root model text commits | `call`, `sequence`, `text`; originating `turn` and `attempt` |
| `call` | a Call changes state | `call`, `target`, `state`, `sequence`, `attempt` when reporting an Attempt, state-specific details below |
| `session` | a Session's state or display name changes, and once on connect for every Session that has not ended | `instance`, `revision`, `state`, `selector`, `title`, `preview`, `parent`, `goal`, `binding`, `budget_owner`, `budget_limit`, `balance`, `tokens_charged`, `blocked_calls`, `running_calls`, `context` |
| `delta` | the running turn streams text or a reasoning summary | `turn`, `attempt`, `content_kind` of `text` or `reasoning`, `text`; no `sequence` |
| `problem` | an inbound object is rejected or a client-visible failure occurs | `text`, optional `id`, and `session` for Session-scoped runtime failures |
| `history_limit` | protected history blocks cleanup, its retained byte count changes, cleanup recovers, or a client connects | `retained_bytes`, an integer or null |
| `sessions`, `recall`, `workspace`, `settings`, `renamed` | a request is answered | `id` and the requested result under `items` |

`control` projects a retained context notice into its owning Session.
Its `input` identifies the stored Input. Clients merge it with history under `input:<input>`.
History restores runtime context notices after reconnection. Ordinary command Inputs remain outside the conversation display.

An uncorrelated `problem` with `session` belongs to that Session, even when another conversation is selected.
Clients retain independent conditions for different Sessions. A `problem` without `id` or `session` describes a backend-wide condition.
Correlated failures retain their original request owner.

The Session snapshot is the sole goal-state notification, including waiting, completion, failure, cancellation, and reconnection.
Clients use its `goal` field; no separate `goal` event is emitted.
Clients and backends use the same protocol. Compatibility with earlier protocol formats is not supported.

`history_limit` reports the current store-wide cleanup condition without a request identity.
A nonnegative `retained_bytes` value reports the protected payload size when cleanup cannot meet its budget.
Null clears that condition, including after reconnection.
Clients update one condition and preserve its dismissal while the condition remains active.

For `call`, `sequence` identifies the Attempt or control that changed its state.
Running adds an `arguments` preview. Settling adds a `result` preview or
`problem`. Waiting to retry adds `retry_at`. Previews stay within the content
preview limit.

Session snapshots carry the backend's `instance` identity and an increasing `revision` within that instance.
Runtime reads each Session's durable snapshot facts in one transaction.
App maps those facts to the protocol and numbers snapshots in publication order.
Clients accept newer revisions for each Session and reject older snapshots from either source.
Reconnection resets the instance binding and refreshes cached Sessions; callbacks from the old connection remain invalid.
These versions describe observations of display state. They are separate from durable history positions.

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

`reply` carries model text. A Session snapshot's `goal` carries recorded goal state. A client can
present them together, but must not infer goal success from text alone.

A `delta` is presentation, not a record. It carries the text of a running turn
Attempt as the adapter streams it. The committed reply supersedes the matching
Attempt's provisional text. Clients keep streams separate by Session, turn, and
Attempt. Clients ignore late deltas from ended Attempts. A retry starts a new
stream, never appending to its predecessor.

A new live conversation entry appends to the displayed order. Further deltas,
delivery confirmation, and retained history update that entry in place by
identity. Record sequence numbers do not move entries already presented. History
pages insert previously unseen records around the existing entries without
changing their relative order. When first opening retained history, show an
Attempt's reasoning summary before its answer at the same record position. This
retained grouping does not reconstruct the arrival timing of individual deltas.

Live fragments have no retained position. Root replies publish bounded text parts in model order.
Each `call` field identifies a presentation part; `turn` identifies the durable model Call.
Parts share the completed Attempt position in `sequence`. Their fixed-width ordinal suffix preserves ordering when positions match.
Retained history replaces the matching provisional entry regardless of the delivery position.
It preserves exact content already read from that same record.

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

On event subscription, the server sends one `session` object per accessible unended Session, then streams authorized changes. Older facts are read through `recall`; a
connection does not replay history.

Notifications can arrive out of order as concurrent work completes. Compare
recorded facts by `position`, not delivery order. Ignore older Call snapshots.
Repeated receipts and queries may refer to older records. Streamed deltas have
no position and appear as they arrive. Each object is flushed.

## Local access

The backend serves one user on the local machine.
TUI and local scripts can inspect and control all of that user's Sessions.
Session bindings still constrain agent tools, file access, and delegation.

The backend listens only on loopback and requires its generated access key for requests and event subscriptions.
Clients load the key automatically from the private application directory.
The user manages no accounts, roles, or caller credentials.
The key protects the local endpoint; it grants no additional tool or filesystem permissions.
Clients accept only the discovered local endpoint and never follow redirects.
Access keys stay out of workspace files, configuration query results, logs, and model context.

User inputs retain the fixed `operator` principal and `local` channel for durable identity and request deduplication.
Changing the access key does not change Session or request identities.
Parent messages, child reports, Call results, and Runtime events retain their actual sources.
A child report never becomes a user instruction merely because both belong to the same user.

## HTTP input

All clients present the local access key as a bearer credential.
The backend verifies it before handling a request or subscribing to events.
The HTTP transport has two endpoints:

| endpoint | response |
|---|---|
| `POST /request` | One JSON receipt, query result, or problem for the supplied protocol object. |
| `GET /events` | The user's Session snapshots and live notifications as NDJSON (`application/x-ndjson`). |

A POST must finish reading and handling its request within ten seconds.
HTTP 401 means authentication failed. HTTP 400 rejects malformed bodies; HTTP 413 rejects oversized bodies.
Accepted protocol requests use HTTP 200, including a protocol `problem` that refuses an action.

A receipt confirms durable admission. Later queries and events report execution progress and results.
An event-stream failure does not determine whether an independent POST succeeded.

The backend serializes subscription registration, initial snapshot enqueueing, and live publication.
Initial snapshots precede live notifications on that stream.
Clients compare recorded positions only for notifications that carry `sequence`.

Events contain the same JSON objects as other notifications. Blank lines can be ignored.
The server sends periodic blank lines to detect idle disconnections.
Streams stay open until disconnection, shutdown, or a queue or write limit closes them.
After a gap, clients use `recall` to read retained committed history.
The stream does not replay provisional output or provide an event cursor.
Clients mark unfinished streamed text as possibly incomplete after disconnection.
A later committed reply replaces that provisional text.

A client observes successful subscription before submitting work whose provisional output it needs to display.
The server flushes stream headers after registering the subscriber.
Clients process HTTP responses and events independently; either can arrive first.
Request responses carry the request `id`; events carry their Session and record identities.

Clients reuse HTTP connections and read events as they arrive.
An event stream must leave request capacity available for controls and queries.
Each stream has an 8 MiB output queue, including the current write.
A full queue or a write exceeding ten seconds closes the stream.
Request and response handling remain bounded while other streams are slow.
Event streams and POST requests have separate admission limits, each bounded by `limits.max_clients`.

## Capability inspection query

`settings` with `operation: "capabilities"` is a read-only query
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

Pagination binds the Session, binding/catalog snapshot, availability
projection, and query. Include availability and activation results in the
version. Filesystem permission changes can change availability without changing
the binding or catalog. A changed projection requires refresh instead of mixing
pages.

Each response obeys the protocol output bound. It marks descriptions that it
shortens. A failed query remains a failure, not an empty or fully available
list. Availability is observational and never authorizes a subsequent Call.
