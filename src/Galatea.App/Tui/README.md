# Galatea.Tui

Tui is an App module group that presents conversations and handles client interaction. It depends on
[Protocol](../Protocol/README.md) for backend communication and
[Terminal](../Terminal/README.md) for input, output, layout, focus, and
text editing. It builds transcripts and panels as Terminal elements. The shared
backend owns agent execution. Each client owns its interaction state and local
commands.

This document defines the client architecture: shared interface operations, interface responsibilities, state ownership, and terminal rendering. The [source map](#source-map) lists the implementation files.
[Implementation status](../../../docs/status.md#client) records remaining client gaps.

For transition changes, read [state ownership](#state-and-module-responsibilities).
For new I/O, read [effects](#event-processing-and-effects).
For frame changes, read [rendering](#rendering).
[Local interface](../../../docs/client.md) defines operation and lifetime contracts.
[Terminal client](../../../docs/terminal-client.md#scope) defines the required workflow and optional extensions.
[Client acceptance](../../../docs/testing.md#client-acceptance) defines verification requirements.

## Project boundary

[Architecture](../../../ARCHITECTURE.md#responsibilities-and-dependencies) defines assembly and module ownership.
Tui owns conversation presentation and interaction; Terminal supplies independent input, editing, layout, and frame output.
App supplies typed operations to Tui and owns script serialization.

## Interface operations

App owns the host and its shutdown; Tui owns input and display.
Standalone mode connects them through injected in-process operations.
Shared mode connects clients through App's local transport adapter.
Both adapters expose the same submission, control, query, and event operations.

Client form does not define a separate protocol or execution layer.
[Shared operations](../../../docs/client.md#synchronization) defines the contract and its transport representations.
Tui does not access the store or create execution loops.

Several clients can submit to the same Session and subscribe to its updates.
The host owns committed message order, Session state, and cancellation.
Each client owns drafts, navigation, selection, and stream presentation.
Incoming shared updates must not clear another window's unsent draft.

```text
Clients -> App operations -> host
host events -> subscriptions -> each client's view state
```

Connected views receive committed updates and available stream deltas.
History queries repair missing committed entries after reconnect.

Each conversation retains its last completed history boundary and one pending history read.
Snapshot positions trigger bounded reads; all missing pages complete before the boundary advances.
Live updates merge during these reads, while drafts and older-history navigation remain local.
The interface displays synchronization progress and failed history reads.
A changed `path_position` invalidates cached conversation records and pending history reads.
The client reloads the selected prefix while preserving local drafts.
An accepted local prompt-edit request separately restores its prepared text and attachment references into its originating composer.
Other clients preserve their own drafts.
Preparation and restoration use pending-request contexts, without a separate queue or history-version browser.

[Snapshot synchronization](../../../docs/client.md#synchronization) defines bounds and active-operation restoration.
Request identities and stream identities prevent duplicate or stale rendering.
Rendering and navigation never create model requests.

Closing an attached client releases its view and connection.
Exiting standalone mode or selecting Quit agent shuts down the host and all owned execution.
The client shows its mode and the scope of each action.
[Application lifetime](../../../docs/configuration.md#commands) defines these rules.

## Terminal state and rendering

The terminal interface uses Model–View–Update (MVU). A pure transition returns a replacement
snapshot and effects. Effects describe external operations. Views read the
snapshot. Effect results return as events.

Independent I/O can run concurrently,
but the client commits state changes in sequence. Rendering never starts
requests or repeats actions.

```text
user action / backend notification -> update(state, event)
                                       |             |
                                   new state       effects
                                       |             |
                                      view      asynchronous I/O
                                                     |
                                                 result event
```

`ClientTransition.update` is the complete entry point for the terminal host and
interaction scenarios. It combines event handling, navigation, Git refresh
decisions, and presentation updates for affected conversations. The caller supplies terminal
dimensions explicitly. When the client accepts a shell command, the same
transition records its history and returns the process effect.

Hosts and interaction tests call this entry. Internal reducers accept validated events and do not repeat transport validation or navigation.

Conversation owners report the targets they change. The transition consumes those targets before committing
its snapshot; presentation does not discover changes by traversing all conversations or Calls.
Frame preparation supplies only the reader keys actually presented in that frame.
Scroll and prepared-reader feedback commit view state on the owning UI loop through `ClientTransition.commitTerminal` and `commitReaders`.
These commits run no reducer and produce no effects, so they cannot drop or start requests, and they request no other frame.
A focus change that affects client policy enters `ClientTransition.update` as an action after the frame.

Composer edits, input-history navigation, and submission use the same transition.
Submission allocates identities from state and clears a draft only after local acceptance.
Reference searches return delay effects. Their result events carry the editor identity, revision, query, and originating conversation.
`TextEditor` revisions are unique across all editors, so an editor that replaces another never matches a revision captured from the one it replaced.
Reference captures use the same revision check before they splice into the composer.
The transition rejects stale delay events before sending a search.

| state | owner |
|---|---|
| execution facts: work, outcomes, authority, budgets | The host owns these facts. Clients hold display copies. |
| selected Session, active view, picker, pending requests, user processes | Each client owns its local state. |
| drafts, references, editor cursor/selection/undo, filters, pages, details, focus, reading anchors | The originating conversation or control owns these values in the client snapshot. |

Editors and readers expose immutable values from the client snapshot.
Each form field owns one editor containing its text, cursor, selection, and undo history.
Each conversation owns its drafts and configuration editors.
Each browser page owns its filter and path editors.
The snapshot stores every editor once, under a typed key that identifies a message draft, shell draft,
conversation field, or page field. Page keys use the retained view identity, so covered and saved pages keep their drafts.
Discarding a page releases its editors when no retained browser owns that identity.
One `PanelAction` route carries a typed page or conversation owner; inactive pages cannot apply actions.
Panel variants retain accepted reply data in a discriminated union, separate from navigation metadata.

The connection sender closes admission through its bounded Channel and joins the same worker on finish.
Each user-shell pipe owns its decoder. Immutable bounded captures pass through a bounded queue to one preview consumer;
process cancellation uses the owned token instead of sharing a process field with the UI.
The shared glyph cache has one process-lifetime owner and one global budget across immutable reading snapshots.
Its short critical sections protect cache lookup, eviction, and accounting only; they run no rendering, callback, or I/O.
This resource synchronization remains separate from client state commits on the UI loop.

Page kinds, settings scopes, and setting fields use closed types.
Labels and terminal control keys are produced at presentation boundaries.
Fields such as token budgets have dedicated keys, without string-based page and scope combinations.

Reader keys store their conversation, page kind, and content slot.
Editor keys retain each draft or field's concrete owner.
Focus regions and key actions retain their identities until presentation.

Protocol decoding converts known state and content values to explicit cases.
Unknown response values retain their text for display.
Retained-text selectors distinguish body text, arguments, and indexed parts.
Shell-output copying explicitly projects the retained body.

Message requests and deferred submissions retain their origin: the composer or an identified shell display entry.
Receipts use this origin to update the corresponding entry; they do not decode request ID prefixes.
Queued shell output remains local when Session creation fails or the connection closes before submission.
Shell sharing state generates its display text, without editing a previous label.
An admission receipt preserves any history already loaded at the same or a newer position.
Input actions use the retained input identity; a display ID cannot supply a missing identity.

History targets contain the record identity and an optional display entry.
`RecordId` distinguishes retained records from display keys throughout history requests, replies, and client state.
Storage access and display formatting explicitly extract its text.
Record-text reads require a recorded identity. Content-byte reads use their explicit digest and optional record association.
Each item derives one `RetainedEntry` containing its record identity and display key.
Read requests, chunk progress, and deferred copies use this value to identify their source.
The retained-read module constructs record-text and content-byte requests.
Automatic reply completion uses the same item lookup as explicit reads.
Tool history carries its tool name independently of its label, and its host `summary` supplies the header and request detail.
Changing a label cannot change how a tool Call is presented, and no client code branches on a tool name.
The client formats tool arguments and results with one generic formatter.

List selections use page and slot identities, independent of terminal widget keys.
Composer controls have explicit identities for focus-dependent behavior.
Terminal keys encode these identities only where the client connects to the terminal framework.

Session filters, capture kinds, diff comparisons, file-search kinds, and provider kinds use explicit cases.
Configuration text and protocol strings convert to these cases at their boundaries.

Setup and default settings use the same field editors within their originating conversation.
Configuration drafts record edited field names and the reviewed version; submission reads text from those editors.
Cursor movement alone does not stage a configuration edit.
Refreshing settings replaces untouched field text and preserves edited fields, including their cursor and undo history.

Conversation state, file reading, and active panels stay independent.
Opening an overlay or drawer over a file preserves the inspected file state, and the client derives surface layout from terminal size.

One interface can manage multiple Sessions with separate drafts and reading positions.
Switching views preserves ongoing execution.
Exit behavior follows the selected standalone or shared mode.
Selection and clipboard data stay local and never become agent requests.

The interface reads host facts through operations supplied by App.
Notifications update their source Session.
Query replies must also match their request `id`.
Context refusal notifications and retained history share the same Input identity and position.

Clients retain these notices in their source conversation, including when another conversation is selected.
Other host diagnostics retain their Session identity through App projections and feedback handling.
Keep the active history read separate from the latest requested jump.

Repeated jumps replace the pending target.
After the active read succeeds or fails, the client processes that target.

Shutdown or rebinding clears pending navigation.
The [stream lifecycle](../../../docs/client.md#notifications) defines provisional text and
confirmation.

## State and module responsibilities

Keep one snapshot with received facts, history, conversation interactions,
client navigation, and pending-operation identities. Group these values by
lifetime. Switching a Session changes navigation without rebuilding that
Session's interaction state.

`ClientSnapshot` holds that snapshot. Focused modules operate on the same immutable value.
Conversation rules own source identity and history merging. Request rules own correlation, supersession, and feedback ownership.

History search and record details derive their identity from the request, without separate purpose tags.
Pending requests retain only additional client context, including message origin, capture editor position, and settings destination.

Unconfirmed answers come from pending requests, independently of the current Session question and active panel.
Closing a panel or resolving the shared question cannot retire an unconfirmed request.
Retained-read rules own chunk progression, validation, and deferred copying.
The coordinating transition composes these rules and returns effects.

History parts retain the shared `HistoryPart` type through presentation.
App supplies retained text and content ranges as `RecordTextSlice` and `ContentSlice`.
Owning operations validate required fields, byte lengths, and completeness before client state accepts a response.
Views use typed content slices without reading JSON fields again.

Session lists use `SessionPage`, with a `SessionSnapshot` and ordering fields for each row.
Capability queries return `CapabilityPage`; rename receipts identify their Session.
Transport decoding validates these values once, before request matching and client state changes.
Views read typed records and preserve accepted page order during live updates.

Settings use `SettingsRequest` and `SettingsSnapshot` from the operation boundary through client state.
Panels read these values directly; they do not reinterpret settings JSON.
[Settings operations](../../../docs/client.md#settings) defines edits, validation, and failure behavior.

Model and connection setup panels request settings when opened. Each panel owns its response snapshot and never falls back to startup defaults.
`conversationDefaults` supplies effective and project defaults for new conversations; it is not a saved-configuration editor snapshot.

Settings refresh replaces only the request held by the active view.
Covered views retain their requests, including earlier instances with the same panel name.
Panel names group feedback; they do not identify a navigation instance.
Each opened panel has a client-local page identity and one entry in the page table.
Pending requests store that identity. Read responses update the matching page, whether visible or covered.
A dismissed page cannot receive data or be restored through its old identity.
Reopening allocates a new identity; refreshing the visible page keeps its identity.
Opening the visible Question panel refreshes its question without adding a navigation frame.

Each browser page owns its results, continuation cursors, directory tree, filters, and selected items.
Page actions carry their originating identity through the event queue, including queries and navigation.
The transition accepts actions only from the active page; covered and dismissed pages cannot affect another page.
A compound action validates its originating page once, then applies its steps in order.
This permits operations such as closing a menu before copying its selected content.
Reference choices use the same page renderer and action validation.
Pointer activation captures the displayed row; keyboard activation resolves the current selection only within its originating page.
The attention browser opens as a temporary page with independent filters.
Closing it reveals the preceding page without copying or restoring its fields.
List view identities belong to their pages, independently of terminal focus keys.
Terminal view state retains each list's selection position and scroll offset under that identity.
Reopening a saved browser preserves its view identity; covered pages keep separate identities.
Discarding a page also discards its list view state, unless a saved browser retains it.
Rendering and continuation validation read that same page, including while another page covers it.
Closing the last page of a browser kind can retain its snapshot for that conversation.
Temporary pages do not replace saved browser snapshots.
Reopening transfers the snapshot to a new page and removes the saved copy.
Saved snapshots contain no pending requests and cannot receive replies for dismissed pages.

Configuration writes belong to pending operations, not a panel's read slot.
A successful write updates saved settings and confirmation notices in all current and covered configuration panels.
It retires outstanding editor reads and resolves their failures, including failures from closed views.
Late replies cannot replace the confirmed settings.

Explicit refresh after confirmation starts a new read. Running defaults and project-default reads remain independent.
A failed write preserves editor reads and drafts, and reports its own failure.

Configuration writes never supersede earlier writes.
Each client admits one configuration save until its response arrives; pending requests supply that state without a separate lock or queue.
Repeated saves emit no additional write. New edits remain local and require explicit submission after the pending save completes.
Disconnect retires the pending write locally and preserves the draft. Reconnect does not resend the uncertain write automatically.

The transition validates settings editor text before it constructs a typed `SettingEdit`.
Default settings and connection setup share a `ConfigurationDraft` identifying edited fields and their reviewed configuration version.
Refreshing settings never changes that version. Explicit review can retain edits against the displayed version; discard removes the draft.
A matching save receipt clears the submitted draft only when its version and values remain unchanged.
Edits made while saving remain available for review, including when another conversation is selected.

The default draft owns its selected field. Session settings retain a separate selection, unaffected by default-save receipts or discard actions.

Workspace requests use `WorkspaceRequest` and operation-specific `WorkspaceAction` values through App and pending client state.
Client actions construct typed requests directly, and the transition allocates their request identities.
Request construction does not round-trip through JSON.
Protocol encoders compose fresh JSON nodes and serialize the complete message at the transport boundary.
Capture-source validation separately measures encoded bytes to enforce its size limit.
Response matching reads typed paths, positions, limits, cursors, and capture provenance from the pending request.
It does not decode those arguments again from JSON.
History reads also derive their source, field, digest, and range from the pending protocol request.
Content reads retain only their display target separately, so late responses can verify the current item and part.
Successful history responses pass concrete slice types to readers.
Reply matching compares the reply operation with the pending request case.

Workspace replies use `WorkspaceReply` from App through client validation and panel state.
Preview and diff readers project text from that same reply, preserving its operation and repository identity.
Response validation returns explicit refusals before changing reader state.
Directory trees, search hits, Git entries, and captured references retain typed records.
Views read those records directly; they do not reinterpret response JSON.
Drafts and recovered submissions keep `CapturedContent` directly; its origin determines the display label.
File captures retain observed ranges and digests; supplied text retains unverified provenance.
Capture actions carry typed `CaptureSource` values from selection through submission.
The client and backend validate these values before sending requests or retaining content.

Workspace previews and diffs use `WorkspaceText` after protocol and request validation.
Each panel or reader owns its typed content; the shared browser model has no preview or diff copy.
Validation precedes state changes and saved-panel navigation updates.
Diff continuations append only to their matching owner's snapshot.

Reader actions and context actions share capture-source construction.
Each pending read has a typed purpose that owns its display item, source identity, and requested byte offset.
Result handling uses those captured values.
Callers pass the purpose directly. Request supersession and feedback ownership compare typed operation keys.
History search and workspace search have distinct keys, even when their displayed names match.
The captured operation supports result matching and explicit retry.

Pending requests also own supersession within each operation and source.
Session metadata, capability queries, draft defaults, directory reads, and request feedback use that ownership instead of separate request tables.
Directory reads use their captured conversation, page identity, and normalized path to determine supersession.
Different pages retain independent reads. Closing a page releases its directory reads; covered pages retain theirs.
Superseded receipts still retire their requests.
They cannot replace current query results or feedback.

Disconnection retires pending workspace reads and clears the matching reader request identities across conversations.
Readers retain loaded content and show an interruption notice. Explicit refresh starts a new read after reconnection.

Feedback stores unresolved conditions. Each condition retains a separate occurrence identity for dismissal and repeated reports.
Capability loading and recovered-message admission use explicit states.
Workspace ownership uses the conversation and directory as a pair, without concatenating them.
Metadata views derive failures from those conditions; an accepted Session snapshot resolves the corresponding failure.
Panel responses update their originating state when the matching pending request retires.
Request identity prevents duplicate application.

The saved request cursor determines whether a list response replaces or extends its accumulated rows.
Lists do not store a separate pending pagination mode.
Directory, Session, and Git browsers retain accumulated entries with their cursor and source metadata in one accepted page value.
Accepted response handlers update browser state directly; no later pass interprets the same reply again.
Covered panels receive results through the same response path as visible panels.
Return navigation restores the saved view without applying its last response again.

Panels share one navigation stack (`PanelReturn`), with each frame retaining its Session, page identity, and focus.
The stack contains no response data, and navigation does not process replies.
Opening or closing panels and the file reader preserves `panelOrigin` focus for dismissal back to the originating surface.
The client releases page data when no active panel, navigation frame, or search return retains that page.
When a pending request retires, its page stops showing that request as loading.
Saved panels use the same response ownership and directory-request reconciliation as visible panels.

Directory requests record their owning page identity until completion or dismissal.
After navigation, the client retires directory requests whose panels have no current or saved view.
This rule covers every exit path and preserves requests from covered panels.
Refreshing the same panel and directory retires its superseded request.

Changing a working directory retires that conversation's workspace requests and clears its workspace views, including saved panels.
Changing back does not restore retired requests.

The host validates workspace paths, limits, ranges, and capture provenance; App decodes reply fields before the client consumes them.
The client checks only what depends on its own state: the reply operation matches the pending request,
and a continuation extends the page, cursor, and version that the owning panel still holds.
Invalid responses finish with an error and preserve accepted data.

Transitions record failures and progress explicitly. Displayed notices are derived from that feedback.
The snapshot does not store a separate notice cache.
Command output display and copying share one range-selection rule. Malformed coordinates produce unavailable output, without replacing the source text.

Response validation failures retain the request identity and originating Session until a successful retry resolves them.
Feedback owners use typed operation and source keys. Internal routing does not serialize or hash these keys.
Directory paths, capture sources, and content fields own separate feedback, so independent failures remain visible.
Repeated requests for the same source share retry ownership; superseded responses cannot clear newer failures.
Preview versions and captured text do not change that ownership.

Local validation belongs to its action. Retrying that action replaces its validation without clearing unrelated conditions.
Uncorrelated diagnostics retain their Session or global scope; they do not populate an idle panel's request error.

Clipboard results retain the originating conversation and operation identity. A successful retry clears only its copy failure.
Copy confirmation clears the submitted selection only if that selection remains current.

| responsibility | boundary |
|---|---|
| state transitions | Decide delivery, navigation, editing, admission display, and result acceptance. Return a snapshot and effects without device or process access. |
| presentation | Convert transcripts, command availability, and screen composition into elements and typed actions. |
| effect execution | Use injected operations for host access. Own user processes, tasks, cancellation sources, clipboard I/O, and the startup preference read. Accept explicit targets and values. Return result events. |
| terminal primitives | Decode input, resolve focus, arrange controls, and draw frames. These primitives know no Session or protocol semantics. |
| client composition | Connect startup and shutdown components. Do not define conversation or focus policy here. |

Focused transition functions share the snapshot and effects through one entry point.
They create no independent stores or event buses.
Focus restoration and draft recovery are transitions.
Search reveal, return, reference entry, and dismissal use explicit actions.

The `UiApp` event loop is the sole owner of the committed client snapshot and local effect admission.
Input, actions, notification delivery, layout commits, and focus feedback run on that loop.
Background operations publish their results through its bounded mailbox and await admission when it is full.
They do not mutate the snapshot or local operation registries.
The mailbox preserves delivery order and reserves capacity until dispatch finishes.
Input and posted actions have separate admission budgets; resize and redraw signals coalesce separately.
Closing the loop rejects later posts and wakes blocked producers.

Clipboard writes run outside the loop. The committed snapshot's pending clipboard operation provides single-flight admission.
The client reads `tui.json` once at startup for avatar options and reports a load failure as a notice; it never writes preferences.
Completion returns to the loop with its originating operation identity.
Focus feedback coalesces and commits before preparing the next frame.
Frame preparation only reads that committed snapshot and returns an explicit layout commit.

The host supplies terminal interaction and layout measurements without replacing the complete client interaction state.
Tui selects semantic focus from the available controls.
The terminal host applies that selection through internal terminal primitives.

`ClientComposer` derives composer eligibility, omni-palette visibility, and geometry from the committed snapshot.
Input routing, reader reconciliation, and frame composition use these same rules.
Editor measurement reserves the two prompt cells and the insertion cursor.
Layout reads the follow flag without materializing hidden transcript content.
Composer focus identifies the editor, separately from adjacent buttons in the same region.

`ClientBottomPane` selects contextual hints and composes the composer, controls, and footer.
It receives explicit action callbacks and owns no connections, processes, or mutable state.
The terminal host connects those actions to transitions and resources.

Tui owns semantic styles and shared compositions for pickers, activity,
notices, and hints. Internal terminal modules own generic editing, selection, layout, and
drawing primitives. Add a primitive only for a concrete interaction.
Extract reusable transitions when actual clients can share them.

## Event processing and effects

The client applies each event within one serialized boundary.
It reconciles affected interactions, commits the snapshot, and then schedules
effects. During the commit, do not expose intermediate state or dispatch events
recursively. Allocate request identities from state. Capture external values
at initialization, or supply them as event data.
Queue synchronous effect results until all effects from the triggering event have been scheduled.
Process those results before returning to the next input or backend event.
Stopping the host discards queued results and refuses later events.

Route decoded terminal input in order. Apply focus, dismissal, and mode changes
before the next key in the batch. Synchronous input follows the same commit
rules as backend events. Combine ordinary text into one edit only when it is
equivalent to sequential grapheme insertion. End that text run at a binding,
focus change, or mode change. Custom handlers remain sequential unless they
explicitly permit combined input.

Process input in bounded slices. Yield to the frame scheduler between slices.
Keep pending input ahead of later events. Frames must not depend on an empty
event queue.

Submission captures the conversation, draft revision, text, and references.
Local acceptance moves them into pending state and clears that editor revision.
Local refusal preserves the draft and references. For later rejection or unknown
admission, follow the [draft recovery principles](../../../docs/terminal-client.md#interaction-principles).
An effect uses its captured target, regardless of the Session visible when the
effect runs.

Serialize admission requests through one in-process submission path. Do not block state processing on I/O.
Bound pending work. If capacity is unavailable, refuse the operation before it
starts. Message admission capacity includes all conversations, deferred messages,
and messages written without acknowledgement. A write does not release a slot;
a receipt or rejection does.

Accepted messages awaiting model output do not occupy admission slots.
Moving a deferred request consumes no extra slot. Explicitly retrying an
unconfirmed identity also consumes no extra slot. At capacity, preserve the
editor and references.

Apply backpressure to incoming data while keeping input and shutdown responsive.
Combine only adjacent deltas with the same Session, model request, stream generation, and output
kind. Preserve their text order. Do not combine deltas across admission,
completion, interruption, or failure events. Never discard those events.

Each asynchronous result carries its operation, target, and relevant draft or view revision.
Reopening a picker does not make an old result valid.
Late results can retire their operation but cannot change another draft, selection, or focus.
Host events update their source Session even when another Session is visible.

A cancellation request does not prove that an external action stopped.
Application shutdown rejects new effects, invalidates runs, and cancels owned work.
App coordinates process cleanup, storage flush, and terminal restoration within a bounded interval.
Standalone TUI exit shuts down its host.
Attached clients disconnect without host shutdown.
After restart, display stored state; interrupted work shows its settled outcome.

## View preparation

Prepare each frame from one committed snapshot and terminal size.
Return the updated editor viewport, resolved focus, and reader layout.
Commit these values together before drawing.
This commit stores view state only.

It runs no transition, executes no effect, and requests no other frame.
A focus change that affects client policy becomes an event after the frame.
Hit regions and cursor belong to the presented snapshot.
Pointer events use that snapshot's geometry.

Elements opt into right-button dragging through `Bindings.RightDrag`.
An accepted drag captures its initiating button through movement and release, including outside the element.
Capture follows the same active control through redraw and resize; removing or covering that control cancels it.
Other buttons cannot move or release that capture.
A drag suppresses its pending click; a stationary release invokes it.
Without an accepted right drag, `RightClick` runs on press as before.
Transcript views use this callback only to copy an existing selection; keyboard actions own their operation menus.

Editor gestures must not overwrite newer accepted text with an old frame.

Preparation never sends requests, copies text, or starts processes.
Drawing cannot repair state. Reconcile only affected conversations and controls.
Keep reconstructible caches separate from authoritative text, source anchors,
and selections. Cache eviction must preserve those values.

Use the shared frame scheduler to merge invalidations and schedule frames for all views.
Set cache limits from long-history memory and reflow measurements.

Keep retained source identity, offsets, selection, and scrolling independent of reconstructible caches.
Appending text must preserve valid selections, including a trailing grapheme that changes when more text arrives.
Replacement must validate source lifetimes and must not restore an invalidated selection.

Workspace readers identify their path, version, comparison, and range start. Captured previews identify their capture token and digest.
Each displayed content part has a separate reader. Frame preparation saves reconciled reader state before drawing, including selection invalidation.
Cache eviction cannot change these behaviors.

Choose segmentation, geometry reuse, glyph caching, and visible-cell materialization from measured workloads.
Bound cache memory independently from retained source data.
These are implementation choices, not required algorithms.
Record optimization evidence beside the implementation when it is needed.

[Acceptance tests](../../../docs/testing.md#tests) cover commit ordering, stale
results, and bounded effects. They also check that repeated drawing changes
neither state nor effects. Real terminal window acceptance has a separate record.

## Rendering

The optional [terminal avatar](../../../docs/avatar.md#ownership-and-frame-flow) uses a dedicated App helper process for assets and GPU work.
The client receives bounded character frames and publishes them to the existing terminal host.
It reads selected-conversation presentation state and cannot submit messages or alter host execution.


Each frame is a cell grid. Cells contain graphemes, wide-grapheme continuations,
styles, and optional links. Compare each frame with the last successfully written frame.
Write only changed cells. If the terminal supports synchronized output, write
these cells as one update.

View preparation derives the frame, cursor, and pointer regions from the
snapshot and terminal size. The focused editor's cursor marks its insertion
point for the terminal's input method editor (IME). Layout, cursor placement,
hit testing, and output use one width rule. Qualify that rule against actual
CJK, combining, emoji, and ambiguous-width rendering for each terminal and font.

Drawing performs no I/O. The frame scheduler combines invalidations and lays out
batched stream updates together. Measure the frame interval from the start of
rendering, including preparation and output time. It draws nothing while idle.
`UiApp` accepts an optional `frameInterval` from zero through one second.
The default is 16 milliseconds. Zero removes the deliberate pacing delay; input processing remains bounded.
`AfterUpdate` runs after an input batch, posted action, or resize, outside the shared state gate.
An application can publish immutable worker inputs there, without waiting for another frame.
`BeforeFrame` runs on the UI loop before each scheduled frame, outside the shared state gate.
It can select the latest external result before view preparation.
Input-only layout preparation does not invoke this callback; exceptions follow the normal terminal cleanup path.
`FrameCompleted` reports monotonic timestamps after successful composition and output.
Its output timestamp records completion of the device write, not terminal painting or monitor presentation.
These callbacks run on the UI loop; exceptions follow the terminal cleanup path.
Input can advance state before `FrameCompleted`; capture frame-specific metadata in `BeforeFrame` instead of reading newer state.

Terminal input and posted actions share an ordered, bounded work queue.
The input budget permits 32 batches and accounts for 1 MiB of decoded payload.
Accounting charges two bytes per text code unit and 64 bytes per event; it does not measure total managed memory.
A batch above the normal byte budget waits for exclusive input admission, up to a hard limit of 33 MiB.
This accommodates the decoder's existing 16 MiB paste limit and the final transport chunk.
The reader suspends admission and further reads when capacity is unavailable; it never drops accepted input to relieve pressure.
Device reads contain at most 8192 bytes.
Startup buffering and active dispatch retain their reservations until handling finishes.
The decoder and one pending admission batch have separate, bounded storage.

Posted actions have 256 reserved slots, separate from the input budget.
`TryPost` returns false when those slots are full, or no run accepts work.
`Post` throws on refusal; neither method waits on the UI thread.
External producers use `PostAsync` to await a reserved action slot.
It returns false when the accepting run closes and propagates caller cancellation.
Loop callbacks use immediate admission or coalesced signals so dispatch can continue releasing capacity.
Reservations bound the number of closures, not the object graphs captured by those closures.
Repaint, resize, and output-ready notifications coalesce outside the work queue and are checked between bounded input batches.
Stop cancels directly; EOF stays ordered after accepted input.
Cancellation wakes asynchronous waiters without running UI cleanup inline in the cancelling callback.

Each `RunAsync` atomically acquires exclusive ownership before starting the device.
Its phases are starting, running, and stopping; stopped means no run owns the device.
A concurrent `RunAsync` fails, including during startup and cleanup.
An already-cancelled caller token prevents acquisition without touching the device.
`Running` becomes true after startup completes and false when stopping begins.

Starting and running accept posted actions; stopped and stopping reject them.
Startup work stays in that run's mailbox until dispatch after initial frame submission.
Stop or failure can abandon pending work; a later run never inherits it.
`Stop` closes admission and marks cancellation synchronously; cancellation callbacks execute asynchronously.
Stopping an idle application has no effect on its next run.
`Invalidate` outside an accepting run has no effect; startup always prepares an initial frame.

Each run owns its mailbox, cancellation source, subscriptions, reader, and writer.
The run retains ownership until I/O, device restoration, subscription disposal, and cancellation callbacks finish.
A stop request during device startup remains effective after `Start` returns.
If device startup was attempted, cleanup calls `Stop`, including after startup failure.
After cleanup, callers can start another run; cancellation from an earlier caller cannot stop it.
Device methods and user callbacks must return for cleanup to finish.

One dedicated writer serializes startup, frame, capability-query, and cleanup bytes.
`TerminalWriter` rejects a second operation while either queued or active transport work exists.
`TerminalPresentation` owns the pending operation, frame metadata, successful baseline, and displayed layout.
A prepared delta identifies its baseline version; submission rejects a delta prepared against an older successful frame.
A repaint generation prevents an older completion from satisfying a newer full-repaint request.
The UI allows one write in flight and keeps subsequent changes as dirty state.
While output is busy, input processing continues without composing replacement frames.
When output completes, compose the latest state at the next eligible deadline.
Never discard an ANSI delta after writing its first byte.
Commit the differential baseline and pointer layout only after the complete write succeeds.
Resize and appearance invalidations survive completion of an older frame.
Observe output completion between bounded input batches, even when the input queue remains busy.

`ITerminalDevice.Write` accepts cancellation and must interrupt transport backpressure.
Shutdown cancels and joins active I/O before stopping the device.
The UI loop awaits the input reader asynchronously before restoring terminal modes.
A write failure terminates the run; partial output never commits a frame.
Cleanup closes incomplete control sequences and requests mode restoration within a 250-millisecond write budget.
If the terminal remains blocked, escape-based restoration is best effort; device shutdown still restores operating-system terminal settings.

Repeated glyphs can use `PreparedGlyph` to validate Unicode segmentation once.
`CellBuffer.WriteGlyph` and `Painter.WriteGlyph` preserve control sanitization, wide-cell ownership, and clipping.

Tool lifecycle updates change existing entries. They do not show incomplete argument JSON as
prose. Streaming shows output and visible reasoning without exposing live request
context.

Transcript summaries retain separate status, action, subject, and outcome parts.
Layout uses these roles for elision and records character offsets for selection.
Formatting inserts separators between parts. Separators inside paths, commands, or results remain literal text.
Changing summary roles invalidates cached layout even when the formatted text stays unchanged.

The client owns scrolling and selection. Paged history, source anchors, and
visible-row drawing work independently of terminal scrollback.

Use a Markdown parser library that reports source ranges for blocks and inline
elements. Retain original text for Copy Markdown.

| content | presentation |
|---|---|
| prose, headings, lists, quotes, and links | Style inline emphasis, code, and links. Wrap to width. |
| code | Preserve literal indentation and lines. Allow syntax highlighting for known languages and horizontal scrolling. |
| diff | Show signs, color, and aligned line numbers. |
| table | Align columns. Provide horizontal access to all cells. |
| LaTeX | Show literal source for inline and block formulas. Preserve that source in copies. |
| incomplete or unsupported markup | Keep the source and pending text readable. |

The client executes neither code nor formulas. It requires no typesetting engine
or image protocol. Completing markup preserves source selection and the reading
anchor under the same item identity.

Recompute affected presentation when text, width, theme, or symbol geometry changes.
A resize preserves source-based selection and the reading anchor where those sources remain available.
Markdown completion can change earlier interpretation, including links and tables.
Reuse cached layout only when its dependencies still match.

Parsing, incremental layout, and cell storage remain implementation choices.
Measure long histories, growing responses, and repeated resizing before adding specialized caches.
After source invalidation, the client can defer layout until a frame or action
needs geometry. Map rows to original source or independent generated regions
for copying and reflow. The editor's cursor and undo state remain independent
of conversation redraw.

When table columns, links, or fences change interpretation, update their affected presentation.
Keep temporary source and previews in the same transcript.
They must never hide the whole response. Finished blocks replace presentation
under the same source mapping. Reflow must not enlarge a selection.

Combine bursts without a typewriter delay. Keep input and the newest visible
text responsive. The client retains control of its viewport and changed-cell
rendering.

Completion reconciles an existing stream with retained source under the same entry identity.
Label unresolved completeness. Changed source replaces content under the same
identity and invalidates its selection.

When viewing or copying requires full content, read the retained source.
Content reads retain the record identity and digest; apply bytes only while both match the displayed source.
If a read fails, retire its pending copy action.
A later text view requires a new copy action to change the clipboard.

Interrupted text stays local and readable with its reason. It never becomes
model history. Retries use new identities.

### Terminal modes and capabilities

At startup, the client switches the terminal to raw input and the alternate
screen. It then enables mouse reporting, bracketed paste, and focus reports.
On exit or fatal error, it restores every mode that it changed.

Before drawing the first frame, the client queries terminal capabilities once.
The query has a bounded wait. An unanswered query means that capability is
unavailable. The answers select these behaviors:

| capability | when available | otherwise |
|---|---|---|
| background and foreground colors | Derive vivid semantic foreground and code/diff accent colors for dark or light terminal backgrounds while keeping the native terminal canvas. | Keep terminal-default canvas and primary text, and use named ANSI 16 semantic foregrounds. |
| color depth | Use 24-bit color. | Map to 256 or 16 colors. Keep diff signs. |
| synchronized output | Write each frame as one update. | Write frames directly. |
| enhanced keyboard reporting | Distinguish chords such as Shift+Enter. | Keep the documented default keys. |
| color-scheme change reports | Follow light or dark switches while running. | Keep startup colors until restart. |

Basic operation never depends on an enhanced capability.
The client disables capabilities known to fail in the detected terminal or
multiplexer.

## Source map

`ClientWorkspaceReads` validates workspace replies against their pending requests before state and navigation updates.
Pagination comes from each saved request. Response handlers update accumulated entries and their cursor together; navigation restores existing state.
Directory reads use pending requests and page identities, without a second request index.
Panels and readers retain typed workspace text through rendering and capture actions.
Open page results live in one table; navigation and pending requests retain page identities.
Each page owns its directory tree and continuation cursors.
Closed browser snapshots transfer to new page identities when reopened; they receive no late responses.
Request supersession and feedback use typed operation keys. History and workspace searches have independent owners.
Field editors own text and editing history. Configuration drafts identify edited fields and their reviewed version.

| files | responsibility |
|---|---|
| [ClientTransition.fs](ClientTransition.fs) | Combine event handling, navigation, Git refresh decisions, and presentation updates in one pure transition. |
| [ClientIdentity.fs](ClientIdentity.fs) | Define page kinds, setting fields, panel/omni control focus keys, and local states. Keep display labels separate from their identity. |
| [ClientModel.fs](ClientModel.fs) | Define the client snapshot, actions, effects, and local value rules. Share exact output selection between display and copy. |
| [ClientEditors.fs](ClientEditors.fs) | Own the shared editor store, typed field scopes, panel actions, saved-default confirmation, and page-editor lifetime. |
| [ClientConversations.fs](ClientConversations.fs) | Own conversation lookup and merging of local, delivered, and retained items. Preserve exact content under source identity. |
| [ClientShell.fs](ClientShell.fs) | Project shell output into display entries and sourced message content without accessing global client state. |
| [ClientRequests.fs](ClientRequests.fs) | Allocate request identities, match responses, supersede requests, and assign feedback ownership. |
| [ClientReads.fs](ClientReads.fs) | Own retained reads, chunk progression, source validation, and deferred copying. |
| [ClientFeedback.fs](ClientFeedback.fs) | Track unresolved conditions and derive displayed notices. |
| [ClientState.fs](ClientState.fs), [ClientDrafts.fs](ClientDrafts.fs), [ClientNotifications.fs](ClientNotifications.fs), [ClientActions.fs](ClientActions.fs) | Own shared snapshot queries and request helpers, manage draft admission and recovery, apply backend notifications, and dispatch client actions. A nested action selects its handler from the action value. |
| [ClientNavigation.fs](ClientNavigation.fs) | Manage focus, nested return paths, and restoration of browser scroll positions. |
| [ClientComposer.fs](ClientComposer.fs), [ClientBottomPane.fs](ClientBottomPane.fs) | Share composer eligibility and geometry across input and presentation. Compose the borderless top header (`header.ribbon`), full-height narrow Inspector sheets (`inspector.sheet`), `75%`-threshold horizon gauge (`composer.horizon`), mode-beamed composer, and contextual hints without host resources. |
| [ClientPresentation.fs](ClientPresentation.fs), [ClientChrome.fs](ClientChrome.fs) | Consume explicitly changed conversation targets, project compacted history summaries to `TranscriptKind.Compacted`, and prepare the current frame's reader layouts. Derive the top header, `75%`-threshold context/token horizon gauge without currency estimates, zero-state silence, child Session list, and activity labels. |
| [ClientEffects.fs](ClientEffects.fs) | Use App's injected communication interface. Serialize connection sends and report completion. |
| [ClientGit.fs](ClientGit.fs), [UserShell.fs](UserShell.fs) | Read local branch metadata and run client-owned noninteractive commands with bounded capture and cancellation. |
| [TranscriptTypes.fs](TranscriptTypes.fs), [TranscriptSummaryLayout.fs](TranscriptSummaryLayout.fs) | Define transcript entries (including `Compacted`), source positions, row geometry, and semantic summary layout. |
| [TranscriptMarkdown.fs](TranscriptMarkdown.fs), [TranscriptLayout.fs](TranscriptLayout.fs), [CodeHighlight.fs](CodeHighlight.fs) | Classify Markdown, highlight code, enforce the `74`-column prose measure, and lay out active 4-line / completed 1-line dynamic audit spines, compacted seams, or appended content. |
| [Transcript.fs](Transcript.fs), [ToolPresentation.fs](ToolPresentation.fs) | Track source-based selection and reading positions while excluding compacted seam decoration from copy text. Present tool results. |
| [ConversationView.fs](ConversationView.fs), [TerminalPanels.fs](TerminalPanels.fs) | Compose the conversation (including zero-state Braille oscilloscope, rewind timeline scrubbing, and user/subagent markers) and dispatch panel variants to their views. |
| [PanelContracts.fs](PanelContracts.fs), [PanelControls.fs](PanelControls.fs) | Define frame inputs, navigation-safe controls, source readers, and the owned tool-details cache. |
| [SessionsPanel.fs](SessionsPanel.fs), [WorkspacePanel.fs](WorkspacePanel.fs), [HistorySearchPanel.fs](HistorySearchPanel.fs), [ReferencePanel.fs](ReferencePanel.fs), [ReaderPanel.fs](ReaderPanel.fs) | Present independent browsers and readers under their page identities. |
| [QuestionPanel.fs](QuestionPanel.fs), [RewindPanel.fs](RewindPanel.fs), [RenamePanel.fs](RenamePanel.fs), [ClosePanel.fs](ClosePanel.fs), [ItemPanel.fs](ItemPanel.fs), [SettingsPanel.fs](SettingsPanel.fs), [ModelPanel.fs](ModelPanel.fs), [SetupPanel.fs](SetupPanel.fs) | Present inline docked gates (`Question` with bare-digit-guarded user-mode approval interlock, in-place `Rewind` with turn-scoped fork, `Rename`, `Close`), retained-item readers, and configuration state without owning editor storage. |
| [BudgetPanel.fs](BudgetPanel.fs), [ToolsPanel.fs](ToolsPanel.fs), [CallPanel.fs](CallPanel.fs) | Present Session controls and structured execution facts. [StatusPanel.fs](StatusPanel.fs) and [NoticePanel.fs](NoticePanel.fs) present Session status and unresolved notices alongside the other focused panel modules. |
| [CommandAvailability.fs](CommandAvailability.fs), [CommandCompletion.fs](CommandCompletion.fs), [ConversationLinks.fs](ConversationLinks.fs) | Define command prerequisites and suggestions. Interpret external and workspace links. |
| [TerminalLayout.fs](TerminalLayout.fs), [TerminalTheme.fs](TerminalTheme.fs), [ElementExtensions.fs](ElementExtensions.fs) | Define zero-modal responsive screen geometry (`AvatarLayout`: proportional `LeftStage`, `TopCameo`, `FullStage`, and `>= 132`-column co-reading stage across `Split`/`Cinema`/`Full` `AvatarStageMode`; `PanelSurface`: `DockedGate`, `BottomSheet`, `RightDrawer`, `ReferencePopup`), native-background semantic foreground palettes (`SecondaryAccent`, Phosphor Teal `Selection`, ANSI 16 fallback when `OSC 11` is absent), and fluent element configuration. |
| [ClientPreferences.fs](ClientPreferences.fs), [ClientClipboard.fs](ClientClipboard.fs), [TerminalKeys.fs](TerminalKeys.fs), [TerminalInput.fs](TerminalInput.fs) | Read client startup preferences (`avatar` configuration in `tui.json`, ignoring legacy display keys) and run clipboard helpers. Define the fixed key bindings and normalize terminal key aliases. |
| [OscilloscopeView.fs](OscilloscopeView.fs), [AvatarView.fs](AvatarView.fs) | Render the pure-CPU `2×4` Braille oscilloscope/formant fallback and optional GPU character stage (`RenderStage`), share session-state choreography (`Idle`, `Thinking`, `Tool`, `Streaming`, `Question`, `Failed`) and co-reading gaze, handle direct mouse camera/stage gestures and `/` or `Ctrl+P` stage commands without custom global shortcuts, and retain conversation operation after renderer failure. |
| [TerminalClientRuntime.fs](TerminalClientRuntime.fs) | Own the current snapshot, connection, active-only 100 ms pulse timer, and running effects. Commit events and coordinate resource shutdown. |
| [TerminalClientView.fs](TerminalClientView.fs) | Prepare each frame's composer, inline `/` slash command menu and `Ctrl+P` omni-palette (`Session:`/`Model:` targets and live preview), inline docked gates, centered `74`-column `BottomSheet` menus, right workspace drawer/sheet, wide-screen Live Rack and subagent strip, and borderless avatar stage from its snapshot. |
| [TerminalClient.fs](TerminalClient.fs) | Assemble the terminal client's resource lifetimes and run it. |

```text
User action / backend notification
                 |
         ClientTransition.update
            /          \
     updated state    effects
           |             |
    Terminal elements  host executes I/O
           |             |
    Terminal.UiApp     result events -> update
           |
     terminal frames
```

Start with `ClientTransition.update`, then `TerminalClient.runWith`.
Hosts and interaction tests share this complete event entry. The host
commits each transition on the `UiApp` event loop before executing its effects. Background results
await admission to its bounded mailbox. Synchronous
effect results wait until those effects have been scheduled. Editor and
reader snapshots survive redraws and Session changes. Closing a client stops its
local commands. Admitted agent work remains with the backend.

The [terminal client](../../../docs/terminal-client.md) defines interaction rules, and the
[client protocol](../../../docs/client.md) defines wire messages. [Client testing and acceptance](../../../docs/testing.md#client-acceptance)
defines the required regression cases and terminal checks. [Galatea.App.fsproj](../Galatea.App.fsproj) lists compilation order
and dependencies.
