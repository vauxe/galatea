# Application interfaces

This document defines terminal and script access to Runtime.
App supplies operations directly or through a local client transport.
[Architecture](../ARCHITECTURE.md#application-lifetime) defines execution ownership and exit behavior.
[Implementation status](status.md#design-transition) records the differences from the running code.

## Shared operations

All clients use the same admission, Session controls, history queries, and tool authority rules.
TUI and scripts are client forms with different input and presentation needs.
Here, a script client calls the agent; a shell tool runs commands requested by the model.

The shared contract defines requests, responses, notifications, and errors.
In-process calls pass values directly.
Transport adapters encode these values when crossing process boundaries.
The operation meanings remain the same; framing and encoding depend on the transport.

| access | representation |
|---|---|
| In-process client | Shared request and notification values. |
| Script standard input and output | Plain text input or selected JSONL requests, with JSONL output. |
| Attached client | JSON requests and notification lines over the local HTTP transport. |

Plain text input maps to a message operation.
[Inbound objects](#inbound-objects) and [outbound objects](#outbound-objects) define the shared operations.
Standalone TUI and script handling call App operations in process.
Attached TUI and script clients use App's local transport.
Transport choice does not change which Session operations an authorized client can use.
Tui owns view state and accepts injected operations.

Multiple clients can display and operate the same Session.
Runtime orders accepted messages by commit order, with stable request identities and recorded sources.
Each message joins the next eligible model request under [Context and memory](memory.md#request).
A second window does not create a second model request or execution loop.

Controls use the same Runtime path from every client.
Goal edits include the revision that the client reviewed; conflicting edits preserve the draft and report the conflict.
Cancellation affects the selected Session, including work submitted from another window.
Unsent drafts, editor selection, and reading position remain local to each client.

Publish committed messages, tool results, replies, and Session changes to subscribed clients.
Use bounded event queues and history positions to detect missing committed entries.
On reconnect or an event gap, refresh the snapshot and query missing history.
A slow or disconnected client cannot block execution or another client's updates.

Connected clients can display matching provisional model deltas.
Deltas can be lost on disconnection; retained history supplies the completed response.
Do not claim identical displays while a client is disconnected or catching up.
Request IDs match submissions and receipts; they do not identify people.
The `accepted.input` wire field identifies the committed history entry for either a message or a control.
Controls remain structured history and do not enter the model inbox.

Register a subscription and capture its immutable Session snapshot and history position in one serialized Session operation.
Queue subsequent updates before releasing that operation; send network data outside the state owner.
The snapshot contains `history_position` and `active_calls`, captured with Session state in one storage transaction.
Context estimates remain advisory and can be sampled separately.
Snapshot notifications and exact Session queries use the same validation.

The client applies this snapshot and reads history through its position.
Live updates can merge during this read; entry identities and positions prevent duplicate or older content from replacing newer observations.
Discard results from a superseded client connection.

The conversation query accepts an exclusive `after` position and an inclusive `through` position.
The cursor binds both limits and the query; changing them invalidates the cursor.
The response repeats the snapshot position; a mismatch fails the read without advancing coverage.
The first read loads a recent page and keeps its cursor for older history.
After reconnect, read every page after the last completed boundary through the new snapshot.
Advance that boundary only after the complete interval arrives.

Keep later snapshot positions while a read is pending; continue from the completed boundary when needed.
The interface shows synchronization progress or a history gap after failure.
Local drafts remain unchanged.
`active_calls` restores current operations whose completed records are not yet available.
Call snapshots retain the string `target` and include `target_kind`: `model`, `compaction`, or `tool`.
The model and compaction categories use `model` and `compact` as their target names.
Tool names remain unrestricted, including these same names.
An absent category is unclassified; clients must not infer a category from the name.
The same fields apply to Call notifications and nested Session snapshots.
An older notification cannot restore an operation absent from a newer snapshot.
These rules require neither a second client event queue nor a durable event broker.

If the subscription queue overflows, invalidate that subscription and require a fresh snapshot and subscription.
Do not drop committed updates silently or block Runtime while waiting for a client.
A reconnect uses this same procedure and reports unavailable retained detail explicitly.
Live deltas remain optional; their loss does not change saved replies or execution.

## Startup and shutdown

The command meanings are:

| command | behavior |
|---|---|
| `galatea` | Run standalone TUI, or standalone script handling when input is piped. Exit owns Runtime shutdown. |
| `galatea serve` | Run the shared host in the foreground until explicit host shutdown. |
| `galatea open` | Attach TUI or script handling to an already running shared host. Never start one implicitly. |

Endpoint discovery identifies an existing host and never authorizes host creation.
Launch does not use automatic detachment or client-count idle shutdown.

Standalone launch starts one foreground Runtime with its TUI or script interface.
Shared launch explicitly starts one foreground Runtime host for the selected application data directory.
Additional clients attach to that host; they do not open a writable store.
Keep connection discovery separate from host creation.
A failed connection does not automatically start or detach another host.

Attachment and reconnect return an expected refusal when discovery is absent,
discovery permissions are unsafe, or the host rejects the readiness request.
Standalone reconnect returns an unsupported-operation refusal.
These refusals retain the diagnostic without throwing an exception.
Failed transport I/O, invalid protocol data, and caller cancellation keep their
exception semantics. A refused attachment closes any acquired HTTP resources
before returning and does not open an event stream.

The Runtime host acquires exclusive store ownership before recovery.
A second host targeting that directory fails without modifying the first host's state.
If standalone mode owns the directory, explain that shared access requires an explicitly started shared host.
Do not silently change its lifetime policy when another client appears.
Use the same Runtime implementation and operation contracts in both launch modes.

Opening a client reads Session state without resuming execution.
Host restart preserves interrupted work and requires explicit resume.
History and Goal persistence do not keep a process alive after host exit.

Quit agent stops new admission, invalidates runs, and cancels owned requests and child agents.
Clean up owned local processes within the shutdown interval.
Save observations while storage remains available.
Retain unfinished Goals and child assignments for explicit resume.
Cancellation of an in-flight request does not itself decide its Goal.

The host request is `{"kind":"quit_agent","id":"request-id"}`.
It has no Session target and uses the connection's existing authority.
When the host accepts this request, it closes admission before requesting cancellation.
Concurrent attachment capture cannot commit a new message after this boundary.
Late model responses remain observations; they cannot admit tools or consume pending guidance.
The host can still save tool results and suspension state.

The response is `{"kind":"quitting","id":"request-id"}`.
It confirms requested shutdown; it does not confirm completed cleanup.
If the connection closes before this response, the client cannot confirm acceptance.
Quit requests bypass the client's ordinary send queue.
A pending response must not prevent the user from requesting host shutdown.
Scripts retain at most one input line ahead of an ordinary send or admission receipt.
If that next line requests quit, it bypasses the pending operation.
An ordinary lookahead line stays ordered; the client does not scan arbitrary unread input for a later quit.
Only the matching `quitting` response confirms the request.
Confirmed shutdown cancels and joins a blocked send; unacknowledged earlier input still produces an incomplete result.

Report incomplete cleanup or save failures instead of claiming a clean stop.
A forced kill or crash can bypass handlers and final writes.
Platform process-tree containment and exit tests establish cleanup behavior.

## Application lifetime

Every client displays its connection mode and the scope of exit actions.
Expose these actions consistently:

| action or event | execution effect |
|---|---|
| Stop work | Cancel the selected run, its open Goal, and owned descendants. Update every subscribed view. |
| Close Session | Stop that Session and reject further input to it. Keep other Sessions available. |
| Close an attached TUI or script connection | Disconnect that client. Leave the explicitly started host and its work running. |
| Exit standalone TUI | Shut down its Runtime and owned execution. |
| Quit agent | Shut down the connected host and all its Sessions. Preserve unfinished Goals for explicit resume. |
| Switch Session or view | Change navigation without stopping execution. |
| Terminate the host or close its owning terminal | Enter shutdown when the operating system delivers the event. A forced kill can bypass cleanup. |

In a standalone TUI, **Quit** (`Ctrl+P`) exits the application and stops its Runtime.
In an attached TUI, **Quit** (`Ctrl+P`) closes that client only.
Quit agent is a separate host action that any authorized client can request.
Its label states that all Sessions on the connected host will stop.
Ctrl+C in the conversation composer interrupts the selected running Session in either mode.

Shared hosts do not stop when the last client disconnects.
The user keeps the explicitly started foreground host running for continued work.
Client presence and reconnection timers do not control Session execution.
Host exit suspends unfinished Goals without marking them completed.
Reconnecting to a running host does not require execution resume.

Standalone scripts drain accepted work after EOF until it ends, waits for input, or reaches a limit.
Waiting for input after EOF produces an incomplete result and process exit.
An unanswered question requires input even when the model has ended its turn without an open Goal.
This result includes unfinished descendants of accepted tasks.
Unrelated suspended Sessions do not change that result.

A standalone signal, broken stdout pipe, or explicit quit starts host shutdown.
An attached script finishes its response handling and disconnects without shutting down the shared host.
Attached script interruption also disconnects; cancelling work requires an explicit Session control.

An input decoding error is reported before admission.
Exit status describes the requested operation and launch mode.
A successful admission receipt does not prove task completion.
Shutdown failure, rejected input, interruption, and incomplete standalone work must produce distinguishable outcomes.

## Additional clients

The shared operations support additional clients without changing Runtime execution ownership.
This refactor delivers the existing TUI and script clients; implementing a browser interface is a separate feature.
A future client must use the same admission, history, authority, and cancellation contracts.
Client disconnection releases its subscription and queue, while explicit host shutdown stops execution.
The architecture explanation HTML is documentation, not an agent client.

## Inbound objects

These are operation meanings, not a requirement to serialize terminal actions.
Script input supports plain text and explicitly selected JSONL input.
JSONL requests carry a nonempty request ID and a Session selector when operating on an existing Session.
Reject malformed input and unknown operation fields before admission.

| operation | purpose |
|---|---|
| message | Admit text and authorized content references to a Session. |
| answer | Admit an explicit answer associated with one retained question. |
| diagnostics | Inspect saved model-request estimates and reported usage. |
| control | Pause, resume, cancel, close, compact, withdraw pending input, rewind, fork, edit a Goal, change a budget, or change Session settings. |
| sessions | List or inspect saved Sessions within this store. |
| rename | Change a Session's display title without changing its identity. |
| quit_agent | Request shutdown of the connected host and all its Sessions. |
| history | Read authorized retained history or exact content ranges. |
| workspace | Browse, inspect, or capture accessible files; explicitly create a directory. |
| settings | Inspect or change supported application settings and Session defaults. |

A message contains the user's text and attachments.
Clients capture the selected Session when the user submits a message; later navigation cannot redirect that message.
Scripts identify an existing Session in their request when needed.
This selector routes the operation; it is not the user's task objective.
New root Sessions use an explicitly selected directory; existing Sessions keep their saved settings.
A working directory does not grant file access.

App records source metadata from the local interface, authorized client connection, or parent relation.
A sender name inside message text cannot override that source or grant authority.
Child messages and tool observations retain their actual sources in history.
Request IDs associate asynchronous responses and deduplicate submissions; they do not identify people.
Neither source metadata nor a request ID needs to appear in the message composer.

The receiving operation checks whether its selected Session exists and accepts that operation.
Goal revision checks belong to Goal controls; tool authority checks belong to tool execution.
Connection access checks stay at the local transport boundary.
Keep these rules in their existing owners rather than adding a general input-validation layer.

Transport and script decoders bound request bodies and lines before reading unbounded data.
File and attachment operations enforce their own byte limits under [Tool interface](tool-interface.md).
Runtime enforces queue and retained-content capacity regardless of the entry point.
Model-context fit follows [Context and memory](memory.md#request-fit).
These are limits on specific resources, not fields or one universal size limit on a user message.
Each owner reports the exceeded limit and whether the operation was accepted.

Save accepted message content, source metadata, and its receipt before confirming admission.
Identical redelivery returns its original receipt; conflicting request ID reuse is rejected.
On refusal, preserve any locally held draft and explain the cause without silently truncating or partially accepting it.
Scripts receive an explicit refusal rather than a successful receipt.
Acceptance does not prove that the model consumed the message or completed an action.

Keep message editing and submission available during model generation and tool execution.
Show accepted messages as saved and waiting until a model request includes them.
Submitting a message does not interrupt current execution.

For immediate interruption, use Stop work.
In the TUI conversation composer, press Ctrl+C to interrupt running work.
[Context and memory](memory.md#request) defines when queued messages enter the next request.

A Goal edit supplies the complete objective and the revision reviewed by the user.
Check that revision and save the edit in one transaction.
A conflict preserves the user's draft for review.
Clearing a Goal stops automatic continuation without silently cancelling already started actions.

Goal reactivation is an explicit revision-checked operation; Session resume alone cannot revive a terminal Goal.
Messages and controls follow the committed ordering and stop rules in [Session state](../ARCHITECTURE.md#session-state).
Goal decisions and status follow [Goals](../ARCHITECTURE.md#goals).

Session settings changes take effect at a model boundary and cannot expand configured authority.
Unknown external results remain unknown observations.
A user can supply attributed evidence or request a new action; no generic resolve operation fabricates a confirmed tool result.

### User answers and request diagnostics

An `answer` request contains `id`, `session_id`, `question_id`, and nonempty `text`.
It returns an ordinary `accepted` receipt or a correlated `problem`.
Answer redelivery uses the question identity, even when the client changes its request ID.
The [question contract](tool-interface.md#user-questions) defines resolution and lifecycle behavior.

Session snapshots include an optional `question` with `id`, full `text`, and `options`.
This is the oldest unanswered question; later questions become available after it resolves.
Question data shares the snapshot transaction and survives client reconnection without loading tool output history.
Terminal controls submit typed `answer` requests; JSONL clients use the same operation.
Ordinary text messages do not implicitly answer questions.

A `diagnostics` request contains `id`, `session_id`, and optional `call_id`.
Without `call_id`, it selects the latest model call in that Session.
The reply contains `kind: "diagnostics"`, the request `id`, and a `data` object.
It includes the saved estimate, reported usage, retained request provenance, and current controls.
`compaction` contains the saved plan and completion result when the selected compaction request remains available.
Its plan reports `estimated_input_tokens_before`, `required_input_tokens`, `estimated_input_tokens_target`, `estimated_input_tokens_limit`, and `covered_items`.
The target limits optional original retention; the limit bounds the complete replacement request.
Successful results report `retained_user_count`, `retained_user_items`, and `retained_user_items_more`; failed and cancelled results omit these fields.
Retained item indices are capped at 32, with `retained_user_items_more` indicating omitted indices.
The result distinguishes `installed`, `failed`, and `cancelled`; it is absent before completion or when no result was recorded.
`elapsed_ms` uses the saved invocation timestamps and is absent until both exist.
Unavailable historical data is absent; `exact_request_available` is false.
The query reads at most two model records and never reconstructs historical wire bytes.

### Input withdrawal

`withdraw_input` is a user control with the selected Session and accepted input identity.
It removes that user message from pending model context, not from retained history.
The operation uses ordinary request deduplication and Session control authority.
It cannot withdraw tool results, child reports, or already consumed messages.

Serialize withdrawal with model dispatch.
Once dispatch has reserved a request containing the input, return a conflict instead of claiming withdrawal.
An unknown provider outcome does not establish that input was unread.
If withdrawal commits first, discard any prepared request containing that input before dispatch.

Commit the withdrawal record and pending-context change together.
Keep the original message, source, and admission receipt inspectable.
Repeated withdrawal of the same eligible input returns its recorded state.
Withdrawal does not cancel actions, undo files, alter a Goal, or clear suspension.
The user can submit a shorter replacement as a new message and explicitly resume.

Clients show Withdraw for pending user input and explain conflicts without erasing the original text.
Other windows receive the same committed withdrawal state through normal synchronization.

### Conversation selection

`rewind` and `fork` use ordinary control requests and deduplication.
The `input_draft` history view accepts `record`, identifying an initial user input on the selected path.
It returns `input`, complete inline `text`, and `references` using the existing captured-content shape.
References contain host-issued tokens scoped to this Session and working directory.
This read retains attachment bytes without changing the conversation path or rereading workspace files.
Missing input, missing attachments, unsupported prepared images, or capture-limit failures refuse preparation.
The client submits rewind only after successful preparation and restores input only after control acceptance.
Conversation input metadata includes `starts_turn` for the selected path's editable boundaries.
Only the user can apply rewind and fork controls to root Sessions.
`before_input` identifies an initial user message on the selected conversation path.
The selected turn and every later turn are excluded.

```json
{"kind":"control","id":"rewind-1","control":"rewind","session":"main","before_input":"entry_..."}
{"kind":"control","id":"fork-1","control":"fork","session":"main","selector":"alternative","before_input":"entry_..."}
```

For `fork`, omit `before_input` to select the current prefix with complete tool pairing.
`selector` must name a new Session.
The accepted receipt identifies the new Session, including after identical redelivery.
Fork preserves the source Session.
[Conversation paths](memory.md#conversation-paths) defines settings, budgets, retention, and execution isolation.

Session snapshots contain `path_position`, the latest committed path replacement position, or zero before any replacement.
When it changes, clients invalidate pending history reads and reload the selected conversation.
They preserve local drafts and discard provisional output from the replaced execution.
History cursors bind the path position; obsolete cursors and snapshot boundaries are rejected.
Ordinary conversation pages follow the selected path and include retained control records.
Explicit search and record reads can inspect excluded facts from their originating Session.

## Outbound objects

The terminal receives typed values and asynchronous events.
The script adapter encodes the same facts into its selected output format.
Standalone Tui calls in-process operations; attached clients receive serialized results from the local host.

| result | meaning |
|---|---|
| host | Host instance and explicit `standalone` or `shared` launch mode. |
| accepted | Input or control has committed under its request identity. |
| quitting | The host has requested shutdown. Resource cleanup can still be running. |
| reply | Completed model text has been recorded. |
| operation | A model request or tool invocation has a recorded observation. |
| session | A current Session snapshot, including its Goal and resource state. |
| delta | Provisional model text or displayable reasoning from a specific request and stream generation. |
| problem | A correlated refusal, execution problem, or application failure. |
| query result | Requested history, content, workspace, settings, or Session data. |

Tool Call snapshots and retained tool items carry `summary`, which tells a client what to show for the Call without knowing the tool.
Its `action` is a short verb phrase; `subject`, `outcome`, and `detail` are optional.
`subject` names what the Call acts on, `outcome` is a one-line result once the Call returned, and `detail` is Markdown request text, such as a host command under review.
The host derives the summary from the tool: the tool supplies action, subject, and detail from its arguments and its outcome from its returned text.
When the latest outcome is a refusal, failure, or unresolved result, the first non-blank line of its problem text replaces the outcome.
The host bounds `action`, `subject`, and `outcome` to one line of at most 512 UTF-8 bytes and `detail` to the preview limit.
The member is absent for model and compaction Calls, for detailed observation items, and for items that are not tool Calls.
A Call snapshot shows the summary of its latest observation; a client treats the text as display text and never parses it.

Host command snapshots can include `approval` with `reviewer`, `status`, and `rationale`.
The field is absent for unrelated Calls.
Approval changes advance the Call sequence and appear in reconnect snapshots.
Review states are defined by [Host execution](shell.md#host-execution), separately from process outcomes.
Retained tool items carry the same decision in their metadata.

Send host metadata before initial Session snapshots, even when the store has no Sessions.
Host metadata includes `protocol_version: 5`; clients reject missing or incompatible versions.
Requests omit absent optional members.
A request accepts null only where its field documents it: settings edits and `bind` `reasoning_effort`.
Host messages omit absent members the same way, and clients reject `null` members.
A member the host always writes is required, so a client rejects a message that lacks it.
Retained items carry typed `ItemMetadata` (`starts_turn`, `withdrawn_input`, `included_inputs`, `approval`, and `shell`); `context_only` message submissions carry typed `ShellCapture` in `capture`.
Only a `diagnostics` `data` object remains a free-form JSON payload whose content stays as written.
Host approval questions permit 32,768 UTF-8 bytes; ordinary `ask_user` text remains limited to 4,096 bytes.
One invocation ID associates its operation, saved result, and stream; no separate Attempt ID crosses this interface.

Session-list replies carry complete snapshots and explicit activity and ordering fields.
Session state, activity, and ordering derive from the same committed facts.
Running tool calls count as running work. Admitted calls count as runnable work.
When no work is runnable or running, a waiting Goal produces `waiting`.
Closure, calls without initial results that block dispatch, pause, and stop take precedence, in that order.
An observed unknown result retains attention priority and its reason without independently blocking further dispatch.
Reject duplicate Session IDs, parent cycles within a page, and invalid ordering values before updating client state.
Malformed Session-list, capability, settings, and rename replies preserve their request ID in a problem response.
Rename receipts must identify the requested Session.

History replies carry `view`: `conversation`, `record_text`, `content_bytes`, or `input_draft`.
Decode them into typed pages or slices before client state accepts them.
Model history carries the exact included input IDs, so incremental client updates preserve pending-input state.
A reply must match the requested view and source; malformed replies preserve request correlation in a problem result.

The transport supplies the actual mode; clients do not infer it from Session state or connection availability.
Keep that mode for its host instance. On reconnect, wait for new metadata before describing the new host's lifetime.
Host metadata never acknowledges a request or changes local drafts.

Correlate results with the original request and source Session.
Late responses must not replace newer drafts, queries, streams, or Goal decisions.
Session snapshots own Goal status; prose replies cannot overwrite that status.
Use history positions for retained observations and request identities for provisional streams.

A committed response replaces its matching provisional text without duplication.
Interrupted fragments may remain readable in the current view but are not confirmed history.
A new application instance reconstructs only retained records.
Opaque provider replay data never becomes displayable reasoning.

Bound event queues, content previews, query pages, and pending input.
Backpressure must preserve responsive cancellation and shutdown.
Storage failures stop new execution; they cannot be downgraded into successful tool observations.

Request validation propagates expected failures as `Result` values. The protocol boundary converts these errors into correlated problems.
A refusal stops later request operations and releases acquired resources.
File, process, and input adapters classify their expected failures where those operations occur.
Unexpected handler exceptions reach the host failure handler, including exceptions whose types also describe input or transport errors.
Request cancellation retains its cancellation semantics.

## History and workspace

The `history` operation requires `session_id` and an explicit `view`.
Views are `conversation`, `record_text`, `content_bytes`, and `input_draft`; each accepts only its own fields.
The obsolete `recall` operation is rejected.
History queries do not start model execution.

History reads retain record identity, source, byte range, completeness, and availability.
A history item's `record` locates retained data; its `id` identifies a displayed entry.
Clients use `record` for reads and pass `id` separately when selecting an entry within that record.
Record identities use `RecordId` in client contracts and remain JSON strings on the wire.
Absent history provenance is unavailable. An explicitly empty record identity fails decoding.
Search results without provenance remain visible, but cannot initiate a history jump.
Conversation navigation uses the record identity and keeps the desired display entry locally.
Legacy `stream:` and `reply:` request identities normalize at JSON decoding; internal callers use retained record identities.
Malformed legacy identities fail decoding without querying storage.

Tool history includes an optional `tool` name, separate from `label`.
Without a `summary`, clients show the tool name as the action and a generic tool result.
Clients never use `tool` or a label to select tool-specific parsing.

Capability kinds and activation states decode into explicit client values.
Their wire values remain strings. Unknown response values remain available for display.
Pagination binds scope, filters, and a fixed history boundary.
Later commits require a new search.
History search examines at most 128 retained records per request.
A page can contain no matches and still provide a continuation cursor.
Continue until the cursor is absent to exhaust the captured history range.
A late read cannot replace a newer observation in the same display item.

Content reads verify availability, digest, byte range, and size limits.
Session identifiers select conversation views; retained content digests are shared across the store.
A missing retained object is unavailable, not permission to substitute a current workspace file.
Partial previews never count as complete source text.
Combine bytes before decoding characters that cross page boundaries.

The `workspace` operation group provides file browsing, search, preview, Git inspection, directory creation, and capture.
These operations use the selected working directory; they do not define another Session or grant file access.
A request selects exactly one Session identity or absolute draft directory.
Each operation accepts its own typed arguments; duplicate, unknown, and incorrectly typed fields fail before execution.
Preview selects a line or byte offset, never both.
Capture selects a file range or supplied text with provenance, never both.

Workspace replies carry their operation name and typed result through App and client state.
The wire envelope includes `operation` beside `kind`, `id`, and `items`.
The operation must match the pending request before the reply can update a view.
Malformed result fields produce a problem with the reply's request identity.
Clients keep accepted content and drafts when a read fails.

Workspace queries use the configured host boundary and the selected Session or draft directory.
The selected Session supplies a directory, not filesystem permissions.
Changing its tools does not change the user's browsing or directory-creation access.
Readers and pickers retain their own paths, query identities, ranges, and observed versions.
Reject stale or malformed results without destroying accepted content or drafts.
Reading multiple files or pages is not an atomic workspace snapshot.

Capturing a file for a message stores observed bytes and source metadata within content limits.
The host retains content and issues its target-bound token before constructing a capture reply.
If token issuance fails, the request returns a problem instead of a capture reply.
Capture and message admission recheck the necessary access and bounds.
A binding change during message preparation rejects admission; clients retain the draft for explicit resubmission.
Binding changes validate external paths before the commit transaction and reject concurrent binding changes.
Committed request redelivery returns its saved receipt without repeating preparation.
Browsing, viewing, or copying alone never sends model input or grants authority.
App adapters validate serialized requests and responses.
Terminal interaction uses typed operation values through either adapter.

## Settings operations

A settings read returns saved defaults, effective host settings, optional project defaults, and the saved configuration version.
Default edits include that version and field-specific values.
An omitted field stays unchanged; a null edit removes its saved value.
Duplicate, unknown, and incorrectly typed fields fail before a write.
Configuration validation checks the complete candidate before atomic replacement.
Saved defaults take effect after host restart.

Clients retain settings as typed snapshots, including their version and model choices.
Required response fields must be present; missing data fails instead of becoming an empty value.
A field without a value is absent, as in every host message.
A failed local edit displays its reason and preserves drafts.
A settings reply cannot satisfy a capability query, or the reverse.

A default-edit draft retains the configuration version reviewed when editing started.
Later reads cannot authorize that draft against a newer version without explicit review.

## Local access

The foreground process runs with its operating-system identity and configured tool grants.
Application files and the store use operating-system access controls.
Standalone Tui and script handling use local process authority directly.
Attached clients require connection authorization at the local transport boundary.
Browser requests also require origin checks.
Model-provider and remote-tool credentials remain necessary for those external services.

All connected clients act for the same user and can inspect all retained Sessions.
Session identifiers route operations and select views; they are not user identities.
Processes sharing an operating-system identity and readable files are not isolated merely by using separate Sessions.
Different users or agents may still modify shared external resources independently.
Galatea enforces its own tool boundary and records only what it observes.

## Capability inspection query

Capability inspection is a bounded read of the host's configured and currently available tools.
It never invokes a tool, calls a model, or connects to a service solely for display.
Report names, descriptions, availability, sources, and bounded failure reasons.
Do not expose credentials or arbitrary environment values.

Pages bind the selected Session, settings, catalog version, and query.
A changed projection requires refresh rather than mixing pages.
Inspection reports an observation; execution rechecks current authority.
