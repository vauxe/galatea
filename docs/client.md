# Client protocol and terminal client

Local programs communicate with Galatea through one JSON Lines protocol.
This document defines its transports, messages, and terminal interface.
Remote systems enter through the HTTP input adapter.

## One protocol

A **client** is a local program that speaks the protocol, such as the terminal
interface or a script. It acts on behalf of the operator; see
[Principal](#principal). A person may also type directly into `open` stdin.

The protocol is one JSON object per line, UTF-8, in both directions. An inbound
line is bounded by `max_input_bytes`; every outbound object keeps its text
within `max_inline_bytes`. For direct input on stdin, a line that is not a JSON
object is a message to the default Session selected by `open` or `serve` at
startup.

Two transports carry the same objects:

| transport | process | use |
|---|---|---|
| stdio | `open` | the client spawned the process and owns its lifetime; EOF closes it |
| Unix domain socket at `clients.socket` | `serve` | the process outlives clients; several may connect, bounded by `limits.max_clients` |

The socket is a file under the default application data directory. Filesystem permissions are
its only authorization, which is the same authority that protects the store.

The local channel and its Session selectors outlive individual connections.
Live notifications go to connected local clients; receipts and query responses
return only to the requesting connection. A reply remains in history even with
no client connected. Each connection has a bounded output queue; a slow client
is disconnected rather than blocking scheduling. Reconnect uses Session snapshots
and `recall`, not replay of provisional deltas or automatic resending of actions.

## Inbound objects

| kind | fields | effect |
|---|---|---|
| `message` | `id`, `session` selector, `text`, optional `attachments`, optional `workdir` for a new selector | admits a message Input on the selected root Session |
| `control` | `id`, `session` or `call`, `control`, control-specific fields | admits a control Input: `pause`, `resume`, `cancel`, `close`, `compact`, `goal`, `budget`, `bind` on a Session; `resolve` on a Call |
| `sessions` | `id` | lists accessible root Sessions that have not ended, with derived state, current goal, balance, and blocked Calls |
| `recall` | `id`, `session`, filters, page token | searches history and content under [Status and recall](memory.md#status-and-recall) |

A new selector creates a root Session in `workdir`, which must lie under
`tools.local.root`, or in the default working directory when omitted. Each
attachment is an explicit local upload, resolved against the Session's working
directory. The adapter saves the complete file before acknowledging admission;
redelivery returns the receipt without rereading the file. Images become media;
other files become references. Uploading a file grants access to those bytes,
not to its directory. HTTP requests cannot supply local paths.

A `goal` control sets or revises `objective`, optional `requirements` (configured
check names), and optional `deadline` (an ISO 8601 UTC instant ending in `Z`).
Use `clear: true` without those fields to clear automatic continuation under
[Goals](../ARCHITECTURE.md#goals).
A `bind` control changes only the supplied fields: `model`, `reasoning_effort`,
`workdir`, `tools`, `read_scope`, and `write_scope`. Omitted fields retain their
values; `reasoning_effort: null` clears that override. Scope arrays replace the
corresponding scope. The resulting binding must fit configured authority.
The tool selection remains saved when scope narrows; only tools available
under the current scope are offered or executed.
The control is refused while a model request is running. Retrying an accepted
request returns its original receipt without reapplying it over later changes.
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
again, including after reconnect or restart. Reusing that identity with a
different target, kind, or content is rejected. Direct plain-text stdin input
receives a server-generated identity.

Every inbound object follows the same bounds and admission rules as any other
adapter. Admission returns `accepted` only after commit; rejection returns
`problem` with the request `id` when recoverable from the input. Query responses
echo their request `id`. Neither acceptance nor a successful socket write proves
that a message has reached the model or that task execution has finished.

## Outbound objects

Every outbound object carries `kind` and, where it concerns a Session,
`session`. An object that reports a record carries `sequence`, the record's
`position`.

| kind | when | fields |
|---|---|---|
| `accepted` | a message or control Input commits, or the same request is redelivered | `id`, `input`, `sequence` |
| `reply` | a model reply Call is delivered | `call`, `sequence`, `text`; originating `turn` and `attempt` for model text |
| `goal` | a goal changes state | `sequence`, `revision`, `state`, `objective`, `requirements`, `reason`, `versions`, `evidence`, `waiting_for`, optional `deadline`, report and unresolved Call references |
| `call` | a Call changes state | `call`, `target`, `state`, `sequence`, `attempt` when reporting an Attempt, state-specific details below |
| `session` | a Session's derived state changes, and once on connect for every Session that has not ended | `state`, `selector`, `parent`, `goal`, `binding`, `balance`, `tokens_charged`, `blocked_calls`, `running_calls`, `context` |
| `delta` | the running turn streams text or a reasoning summary | `turn`, `attempt`, `content_kind` of `text` or `reasoning`, `text`; no `sequence` |
| `problem` | an inbound object is rejected or a client-visible failure occurs | `text`, optional `id` |
| `sessions`, `recall` | a request is answered | `id` and the requested session list or search results |

For `call`, `sequence` identifies the Attempt or control that changed its
state. Running adds an `arguments` preview; settling adds a `result` preview
or `problem`; waiting to retry adds `retry_at`. Previews stay within the content
preview limit. A Session's `context` contains `estimated_tokens` and `window_tokens`.
The estimate is null until pending context presentations have been recorded,
or when the current request cannot be composed. Reading a snapshot never starts
a request or records a presentation. `binding` exposes the current model,
reasoning effort, working directory, tools, and read/write scopes.
`balance` is null without a token budget. `tokens_charged` includes reservations
whose usage is not yet known; descendants share their root's balance.

- `reply` carries model text; `goal` carries recorded goal state. A client may
  present them together but never infers goal success from text alone.
- A `delta` is presentation, not a record. It carries the text of a running
  turn Attempt as the adapter streams it. The committed reply supersedes the
  matching Attempt's provisional text. Clients keep streams separate by
  Session, turn, and Attempt. An ended Attempt's late deltas are ignored; a
  retry starts a new stream, never appending to its predecessor.
  A cancelled, failed, or blocked turn discards it, and the turn's `call`
  object says so. Runtime does not retain these streamed fragments or treat
  them as authorization to execute actions.
- A `reasoning` delta carries the provider's reasoning summary where the
  dialect offers one. It is never replayed; a client that wants to keep it
  prints it into its own scrollback when the turn commits.
- `call` objects cover every Call target: tools, `reply`, `delegate`, `check`,
  `timer`, turns, compaction, and assessment. A child Session starting or
  reporting is visible through its parent's `delegate` Call and through the
  child's own `session` and `goal` objects. Progress retains its source Session.
- On connect, the server sends one `session` object per unended Session,
  roots and children alike, then streams changes. Older facts are read through
  `recall`; a connection does not replay history.
- Notifications can arrive out of order as concurrent work completes. Use
  `position` to compare recorded facts, not delivery order; ignore older Call
  snapshots. Repeated receipts and queries may refer to older records. Streamed
  deltas have no position and appear as they arrive. Each object is flushed.

## Principal

[Architecture](../ARCHITECTURE.md#records) distinguishes request identity
(principal) from the operator's management role. Local clients act as the
operator, with authority for every control. They create
Sessions attributed to that operator. Remote requests use `inputs.http`, which
maps a token to a principal without granting operator authority. Configuration
and filesystem permissions establish these identities; request text cannot.

## HTTP input

When configured, `serve` also accepts authenticated HTTP requests. Bearer tokens
map to fixed principals on the `http` channel. A request cannot choose its
principal or gain operator authority. The principal can use configured tools
and controls on its own Sessions; it cannot inspect another principal's history
or name local files as attachments.

`POST /request` accepts one protocol object and returns its receipt, query
response, or problem as JSON. A receipt confirms durable admission, not task
completion. HTTP 401 means authentication failed; 400 and 413 reject malformed
and oversized bodies. Accepted protocol requests use HTTP 200, including a
protocol `problem` that refuses an action.

`GET /events` streams the principal's Session snapshots followed by live
notifications as newline-delimited JSON. Ignore blank lines. Each connection
ends after 25 seconds; reconnect for current snapshots and use `recall` to read
missed committed history. Streams are bounded and do not keep task execution
alive or cancel it when disconnected. Both endpoints count against the HTTP
connection limit. The local socket keeps its own limit.

See [HTTP configuration](layout-and-config.md#http-input) for credentials and
listener setup.

## Terminal client

Running `galatea` opens `Galatea.Tui`, which depends only on `Galatea.Protocol`.
It uses the [default application directory](layout-and-config.md#application-data),
connects to `clients.socket` when `serve` is running, and otherwise spawns the
agent process in `open` mode over stdio.

New root Sessions default to the client's current directory as `workdir`, subject to
[inbound authority checks](#inbound-objects). Existing Sessions keep their stored
binding.

With `--request <json>`, the client sends one request, prints its matching
`accepted`, query response, or `problem`, and exits. For messages and controls
this confirms admission, not task completion. If the client spawned `open`, it
closes stdin and drains the child's output until the child exits. Scripts that need subsequent
replies and task status keep a protocol connection open.

### Structure

The client follows Model–View–Update (MVU): events update UI state, and that
state determines what the interface displays. State transitions are pure
functions; I/O runs outside them. The terminal framework handles layout,
drawing, and input. MVU does not require a particular framework or widget model.

Runtime owns execution state. The client keeps its display copy, the selected
Session, drafts, and pending user operations. Each piece of editing state has
one owner, whether a widget or an explicit editor model. The client reaches
the agent only through protocol objects.

One client event loop processes state changes serially. The framework owns
its editing and rendering loop. I/O runs asynchronously and returns results
or failures as events, so streaming output
does not block editing. Responses update their source Session; query replies
also match the request `id`. Switching Sessions must not let an old response
overwrite the current view.

A user request is not its outcome: sending `cancel` shows that cancellation
was requested; subsequent server events report what stopped and what is still
running. A failed or disconnected transport does not establish execution state.
On disconnection, unacknowledged messages return to their Session drafts with
an admission-unknown notice. The client does not resend them automatically.

UI updates preserve the draft, focus, cursor, selection, and undo history
unless a user action changes them. Rendering neither starts agent work nor
repeats user actions. Hex1b reconciles the widget tree while one application instance stays alive.
An inline terminal adapter places its frames below committed scrollback;
printing output never restarts the input loop. The client does not implement
a second widget system.

### Screen

Committed blocks go into the terminal's normal scrollback and are never
redrawn: replies, goal outcomes, Call lines with their command, patch, or
result preview, Session notices, the client's own sent messages, and request
answers. On attaching to a Session the client renders its latest `recall`
page first, so a resumed Session is not blank. The live region sits at the
bottom and updates as UI state or terminal size changes:

| line | content |
|---|---|
| provisional text | the running turn's `delta` stream: the reasoning summary as a collapsed dim block, then the text; replaced by the committed reply or removed with a notice |
| status | selected Session, derived state, context fill, balance, running and blocked Call counts |
| editor | the input, one or more lines |

The live region adapts to terminal size and multiline input without overwriting
committed scrollback. Users can scroll, select, and copy history while output
continues.

### Keys and commands

| key | effect |
|---|---|
| Enter | send the editor as a `message` to the selected Session |
| Alt+Enter, or a trailing `\` | newline inside the editor |
| Esc | request `cancel` on the selected Session |
| Ctrl+C | quit the client; under `open` the agent closes after its durable work, under `serve` it continues |
| Up, Down | editor history while the editor is empty |

A line starting with `/` is a command. Session selection is local to the
client; requests and controls use the protocol above. Built-in commands are
`/new [selector] [workdir]`, `/session <selector>`, `/sessions`,
`/inspect [session]` and `/search <text>` as views over `recall`, `/pause`,
`/resume`, `/cancel`, `/close`, `/compact`, `/goal <objective>`,
`/goal clear`, `/budget <tokens>`,
`/model <model> [effort]` and `/scope read-only|write` for `bind`, and
`/resolve <call> ...`. A client may expand a local `commands/<name>.md`
template into a `message`; the agent process receives only that message.
Pasted text stays in the editor until submitted. Enable bracketed paste when
available to distinguish pasted newlines from the send key. Enhanced keyboard
protocols may improve shortcut handling but are not required for basic use.

### Tests

Unit tests cover state transitions, including failed requests and late replies
after a Session switch. Protocol tests cover repeated admission after reconnect,
request correlation, slow clients, and deltas from an older Attempt. An e2e test
connects to a fake protocol server over stdio and exercises streaming while
editing and cancellation while work runs.
Headless rendering tests cover layout and resize behavior. Real-terminal checks
cover Chinese input, multiline paste, scrollback, selection, and copying during
streaming; headless tests alone do not establish their usability. Test categories
follow [AGENTS.md](../AGENTS.md#build-test-and-run).
