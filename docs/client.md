# Client protocol

Galatea uses protocol version 9 between the shared host and its clients, sharing pure domain wire value types (`PermissionMode`, `EscalationPolicy`, `WorkspaceAccess`, `ExtraDir`) from `Galatea.Core`. The codecs in [`FrameCodec.fs`](../src/Galatea.Protocol/Protocol/FrameCodec.fs) and [`ProtocolCodecs.fs`](../src/Galatea.Protocol/Protocol/ProtocolCodecs.fs) define the complete set of wire operations, variants, required fields and optional fields. Each object is closed. The decoder also checks duplicate keys, UTF-8 byte limits and operation-specific preconditions.

## Access modes

Attached terminal and print clients exchange UTF-8 NDJSON over the user-private Unix socket. Every connected client acts as the host user. See [shared host connections](configuration.md#shared-host-connections) for discovery and socket paths.

## Synchronization

The first nonblank line from a compatible host is a connection-level event.

```json
{"v":9,"type":"event","event":"host.hello","data":{"instance":"example","store_id":"c68eb29b25944535a0ac2651994c30aa"}}
```

Client requests carry an opaque ID, an operation and its arguments. A reply repeats that ID and carries exactly one of a typed result or an error. Events have their own discriminator and no request ID.

```json
{"v":9,"type":"request","id":"sub","op":"session.subscribe","args":{"session_id":"main"}}
{"v":9,"type":"reply","id":"sub","result":{"op":"session.subscribe","session_id":"canonical-id"}}
{"v":9,"type":"reply","id":"read","error":{"code":"refused","text":"Session is unavailable."}}
```

Clients check the reply variant and target before completing a pending request. A mismatched message or Group post receipt leaves admission unknown. An explicit Session message retry preserves the command identity and payload. Its socket request ID can change. Errors with a readable, unambiguous request ID go to that requester. An uncorrelated connection error uses a host event. Slow clients that exceed the bounded output queue or write timeout disconnect and can repair their view after reconnecting.

## Requests

| Operation | Purpose |
|---|---|
| `session.list` | Page through summaries with an optional text `query`, the `include_ended` and `attention_only` flags, and a keyset cursor. |
| `session.get` | Read a single Session detail by canonical ID in `args.target`. |
| `session.continue` | Find the most recently active open standalone root in the absolute `args.workdir` and return its detail. |
| `session.subscribe` | Follow one detail stream on this connection. |
| `session.message`, `session.answer`, `session.control` | Admit an input, resolve a question or change a Session. |
| `run` | [Read one submission or resume a held input](#run-lookup-and-resume). |
| `session.rename`, `session.delete` | Set the display title or delete a subtree. |
| `session.history`, `session.btw` | Read committed history or ask an ephemeral side question. |
| `settings`, `profile`, `group.preset`, `group`, `worktree` | Select a typed suboperation using `args.kind`. |
| `host.status`, `host.quit` | Inspect or shut down the shared host. The requester receives the shutdown receipt. Every connected client receives a `host.stopping` event. |

### Subscriptions

Each connection can follow one Session and one Group independently. Use `canonical_id` for a bound Session. Use `session_id` for an initial name lookup, including a selector before its first message creates it. Either form replaces the previous subscription. Omit both fields to unsubscribe. Session details carry a monotonic observation `revision` scoped to the host instance. Clients keep the newer observation when a query overlaps a live update. An existing published Session has a `session.detail` baseline, followed by ordered detail, message, task, provisional text and turn-completion events.

### Host status and deletion

`host.status` returns host metrics and a bounded page of open Sessions and unfinished tasks. The first page reports combined Session storage usage (regular files under `agent/sessions` and owned `<sibling>-tmp`, bounded by a shared 50 ms scan budget alongside the entry and depth caps) when the scan succeeds. Continuations omit that measurement. Pass optional `cursor` and `page_size` to continue across open Sessions or across a single Session's unfinished tasks while keeping every reply within the wire frame budget. Bound reads, edits, controls and deletion address Sessions by exact ID. Root creation and forks appear in listings and status after atomic commit and publication. `session.delete` accepts `session_id` and `force`. Deleting an active subtree requires force; once destructive cleanup begins, finalization runs under host lifetime so client disconnection cannot orphan reclaimed checkouts. The result includes its canonical ID and the number of deleted Sessions.

### Messages

A message supplies text, an attachment list, a context-only flag, an optional turn-scoped `non_interactive` flag (used by headless `-p` turns to suppress interactive prompts—still allowing `Auto` classifier approvals while omitting `ask_user` and denying final prompts without mutating the Session's persisted `escalation`), an optional turn-scoped `json_schema`, and a typed target. A new root uses a selector and creation settings (optional `workdir`—required for managed `worktree`—optional `worktree`, `extra_dirs`, `title`, `provider`, `model`, `reasoning_effort`, `profile`, `instructions`, `raw_prompt`, `tools`, `permission_mode`, `escalation`, and `max_budget`). Subsequent submissions can use its canonical ID.

```json
{"v":9,"type":"request","id":"send1","op":"session.message","args":{"command":{"store_id":"c68eb29b25944535a0ac2651994c30aa","command_id":"m1"},"text":"Run the tests.","attachments":[],"context_only":false,"target":{"kind":"selector","selector":"main","setup":{"workdir":"/work/project"}}}}
```

An attachment can supply the entire message. Paths resolve in the Session working directory and must remain readable until admission. One request accepts up to 32 attachment paths, 64 MiB total and 20 MiB per image. The host validates the input before publishing a newly created Session. It stores supported images as native image parts. Group posts accept text only.

The host commits before sending an admission receipt. Reusing a command ID with the same payload returns the original receipt. A different payload with that ID is refused. For recoverable messages supply `command` with `store_id` from the greeting and a stable `command_id`. The host rejects a different store. Omitting `command` uses the request ID in the current store. The digest covers parsed intent, including the original target and overrides. For an existing Session, `require_idle` (and turn-scoped `non_interactive` or `json_schema` submissions) admits an isolated turn and permits atomic binding or budget overrides. Each ordinary client input runs separately. The receipt's `input` identifies its run. A matching `turn_finished` is a hint to read the committed result.

### Run lookup and resume

```json
{"v":9,"type":"request","id":"read1","op":"run","args":{"kind":"lookup","key":{"kind":"command","command_id":"m1"}}}
{"v":9,"type":"request","id":"read2","op":"run","args":{"kind":"lookup","key":{"kind":"input","input_id":"i1"}}}
{"v":9,"type":"request","id":"resume","op":"run","args":{"kind":"resume","store_id":"c68eb29b25944535a0ac2651994c30aa","input_id":"i1"}}
```

The reply's `items` contains `store_id`, `command_id`, `input_id`, `session_id`, `attempts` and a tagged `status`. Verify the expected store. The status kind is `queued`, `held`, `active`, `answered`, `failed`, `interrupted` or `cancelled`. Only `answered` includes `answer_id`. Fetch its text with bounded `record_text` ranges, including when the Session head has moved. An empty answer still has an ID. If a source Session was deleted, a surviving root fork can supply the answer. Always read the returned `session_id` and `answer_id` together. Only the input and command keys stay fixed across that change. Lookup can return `not_found` before admission commits. Resume explicitly releases a held input in order. See [Agent core](agent.md#loop) for ownership and recovery.

### Controls

The `kind` of a `session.control` request selects cancel, close, compact, rewind, fork, budget or bind. Receipt-scoped cancellation affects only the admitted turn. A rewind moves the active head before the named input and holds queued client runs for explicit resume or cancellation. A fork copies the selected prefix and preserves source ownership of in-flight tasks. See [controls and deletion](agent.md#controls-and-deletion).

A binding change carries its own object (`provider`, `model`, `reasoning_effort`, `workdir`, `extra_dirs`, `tools`, `permission_mode`, and `escalation`). Reasoning effort supports `{"action":"keep"}`, `{"action":"clear"}` and `{"action":"set","value":"high"}`. Omission preserves the inherited or current value. Inline agents and Group preset members use the same wire actions. Saved Group preset files retain their disk representation.

### Side questions

`session.btw` takes a canonical Session ID and a question of up to 32 KiB. The host admits the request for an open, idle standalone Session. The requester receives the ephemeral answer.

### Permission prompts and questions

The selected Session detail includes its pending question and options. A prompt suspends the turn. `session.answer` names the Session and question. Once settled, the original call receives its result.

## Profiles

The `profile` operation lists, gets, saves or deletes reusable single-Session templates. A selector's explicit setup overrides its profile. The host validates profile names, workspace and provider references at the owning boundary. See [profiles](configuration.md#profiles).

## Groups

The `group` operation creates, lists, reads, edits and subscribes to Groups. A Group has a canonical ID and named member handles. The `group.preset` operation manages reusable team configurations. Directory pages contain whole summaries with member counts. The optional `query` matches titles, IDs and member handles case-insensitively. A page may contain no matches and still carry a cursor for the remaining groups. Create and edit receipts carry the Group ID. Subscribe to read members and current detail.

### Dispatch and ordering

Group subscriptions and Session subscriptions have separate lifetimes. A post receipt must match the submitted Group, user author and content. History sequences strictly increase from the requested boundary. A continuation cursor equals the last sequence on a nonempty page. A post targets the Coordinator, all eligible members, named handles, or no recipients. The host accepts all recipients together or refuses the dispatch without a post. Each target then starts independently. See [Group delivery and holds](agent.md#loop). Clients merge committed Group messages with paged history. Member Sessions stream their own provisional text.

A `group.message` event carries the committed message as its `data` object.

## Worktrees

The `worktree` operation lists managed checkouts, applies a sealed checkout to a clean repository, reclaims a checkout, or prunes eligible sealed worktrees. Reclaiming a checkout preserves Session history.

## Notifications

Read the initial directory with `session.list`. Global `session.updated` events carry changes after the connection is established. A `session.removed` event identifies the deleted Session. Binding, questions, todos, context, stored messages, tasks and provisional text belong to the detail stream.

### Session snapshots

A list entry contains a `summary`, activity label, priority and last activity time. Its summary contains the canonical ID, selector, optional title and parent, Group membership, preview, run state and workspace. Display titles and previews each fit in 512 UTF-8 bytes. Pagination uses the ordering tuple of priority, last activity and Session ID. The cursor survives changes above the boundary. The directory is live: a row that moves ahead of the cursor appears on a refreshed first page. The host chooses the page size. A bounded page can contain fewer rows.

Use `session.get` to read one detail without changing subscriptions. Detail carries the active head, binding, budget, todos, question and context. It is also the baseline for the selected Session's live stream.

### Messages and tasks

Committed messages carry their parent and arrival sequence. Their bodies distinguish input, assistant, result, summary and notice. Large content has bounded previews and can be read in UTF-8 slices of 4 to 16,384 bytes. Task records describe the call, state and result. A provisional `session.delta` follows a message anchor and is replaced by the committed assistant message.

## History

`session.history` takes a Session and a tagged view. A record-text field selects a named field such as `{"kind":"text"}` or a numbered part such as `{"kind":"part","index":0}`. Conversation pages return active-path messages and referenced tasks from one bounded transaction. A backward cursor anchors to both the initial tip and exclusive boundary. Text search scans up to 4,096 new records per page. A cursor can accompany an empty page when older records remain. When replaying a tool-result checkpoint, the host reads up to 4,096 additional records. A tool result spanning more records than that checkpoint budget requires the separate Session query tool. If rewind removes the anchor, the host refuses the stale cursor. A forward read verifies that its sequence still belongs to the active branch or ordinary queue.

On reconnect, clients compare the detail head with retained history and page forward to fill gaps. A rewind to an earlier retained head drops the abandoned suffix and provisional text. Other views read a UTF-8-aligned record slice, an input draft or the context breakdown. See [context breakdown](agent.md#context-breakdown).

## Settings

`settings` supports get, update, reload, capabilities and available models. A read returns the validated configuration (including `permissions.mode`, `permissions.escalation`, `permissions.classifier_environment`/`classifier_allow`/`classifier_block`, and MCP `read_only` plus HTTP `headers`), its version, resolved model settings, provider readiness, tool restart state and notices. Credential information contains references and readiness facts. Updates use an expected version and typed section changes. The host serializes cooperating writers through `config.lock`, rechecks the expected version inside the lock, validates the candidate configuration and atomically replaces the file, returning error code `conflict` if the version changed. See [configuration](configuration.md#backend-configuration).

## Local access

Socket lines are capped at 1 MiB before decoding. Blank lines are ignored. Invalid UTF-8 and oversized lines cannot establish a usable connection. An incompatible host handshake reports a version mismatch. Stop the old host before attaching a new client to that directory.

## Wire codec flow

`ClientProtocol.encode` and `Protocol.decode` share the request codec. `Protocol.encode` and `ClientProtocol.decode` share the server codec.
