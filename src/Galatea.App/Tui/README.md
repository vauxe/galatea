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
The terminal client attaches to a shared host through App's local transport adapter; tests and headless hosts use injected in-process operations.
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

Each connection receives live Session snapshots and subscribes to stored messages, task changes, and deltas for the selected conversation. The subscription follows selection and reconnects. For a new draft, the client subscribes by root selector before the first message.
The client keeps the messages and tasks it has read for each Session (`SessionRecords`) and derives display items and Calls from them with `RecordProjection`; live records add rows in arrival order, and history pages merge by record position. Each stored message revision derives the path, abandoned branches, and display order together. Tool items and Call details use the same task records, and the current model Call comes from the streaming step.
History queries repair missing records after reconnect: a Session head the client has not read starts a read after the newest record it holds, and every missing page completes before its history boundary advances.
Live updates merge during these reads, while drafts and older-history navigation remain local.
The interface displays synchronization progress and failed history reads.
A head that moves back to a record the client holds is a rewind: it invalidates the Session's records and pending history reads.
The client reloads the kept prefix while preserving local drafts.
An accepted local prompt-edit request separately restores its prepared text into its originating composer.
Other clients preserve their own drafts.
Preparation and restoration use pending-request contexts, without a separate queue or history-version browser.

[Snapshot synchronization](../../../docs/client.md#synchronization) defines bounds and active-operation restoration.
Request identities and stream identities prevent duplicate or stale rendering.
Rendering and navigation never create model requests.

Closing an attached client releases its view and connection. `/exit` opens the Leave prompt when the attached host has running Sessions. **Leave running** closes the window. **Stop tasks & exit** sends the existing host shutdown request and closes the window only when the host confirms it.
Exiting a standalone client or searching for **Stop background host** and selecting it shuts down the host and its work.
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

Hosts and interaction tests call this entry. It resolves gestures against the current snapshot and composes focused state functions. Those functions resolve feedback through the operation that owns it. Focus, retained pages, and presentation update once after the composed event.

Conversation owners report the targets they change. The transition consumes those targets before committing
its snapshot; presentation does not discover changes by traversing all conversations or Calls.
Frame preparation supplies only the reader keys presented in that frame. After arrangement, the client commits each reader at its canvas size, reserving the activity tip row when present. Drawing reads that committed layout.
Scroll and prepared-reader feedback commit view state on the owning UI loop through `ClientTransition.commitTerminal` and `commitReaders`.
These commits run no reducer and produce no effects, so they cannot drop or start requests, and they request no other frame.
A focus change that affects client policy enters `ClientTransition.update` as an action after the frame.

Slash and omni-palette suggestions carry typed `ClientAction` values.
`CommandSuggestions` derives matches and prerequisites from the same snapshot for rendering and acceptance. `CommandCard` aligns names and descriptions in two columns for both entry points.
An active avatar adds the overlay toggle to both command roots. Searching **Avatar: Display** routes to the closed-choice Display row in Config.
`ClientTransition.update` resolves composer typing, paste, exit, and vertical navigation against the current draft and active surface. It also handles slash and omni-palette selection, the root palette toggle, and conversation links whose rendered Session is still selected.
Reconnect returns an effect for the connection owner.

The client snapshot owns avatar overlay visibility, renderer mode, diagnostics, pause, and camera controls.
The transition updates these values alongside composer edits and submission.
`AvatarView` projects them into the renderer's scene and owns animation and frame coordination.
Camera panning reads geometry from the active renderer and returns the new pan position as an action.

Composer edits, input-history navigation, and submission use the same transition.
Submission allocates identities from state and clears a draft only after local acceptance.
Opening the `@` picker or refreshing it with Enter when no candidate is available starts a local path search immediately.
Query edits debounce that same effect. The runtime cancels the previous search for the conversation, runs `LocalPaths.find` in its working directory, and posts `PathsFound`.
The originating picker accepts results for its current search ID while its page remains open. A working-directory change invalidates that search.
Choosing a candidate inserts `@path ` in place of the typed query. Closing the picker restores the covered gate and its focus.

| state | owner |
|---|---|
| execution facts: work, outcomes, authority, budgets | The host owns these facts. Clients hold display copies. |
| selected Session, active view, picker, pending requests, user processes | Each client owns its local state. |
| drafts, editor cursor/selection/undo, filters, pages, details, focus, reading anchors | The originating conversation or control owns these values in the client snapshot. |

Editors and readers expose immutable values from the client snapshot.
Each form field owns one editor containing its text, cursor, selection, and undo history.
Each conversation owns its message and shell drafts, capability inspection, deferred sends, shell history, and sharing identities.
The editor store uses typed keys for conversation drafts and conversation-scoped fields such as the Session title.
A panel owns its transient field editors, including browser filters and the active Settings edit.
Each `PanelState` case holds its typed data. Sessions holds its accepted page, server filters, selected Session, and expanded children.

The connection sender closes admission through its bounded Channel and joins the same worker on finish.
Each user-shell pipe owns its decoder. Immutable bounded captures pass through a bounded queue to one preview consumer;
process cancellation uses the owned token instead of sharing a process field with the UI.

Panel kinds and setting fields use closed types.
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
A refused or unconfirmed prompt restores its original editor if its composer is still empty at the revision left by submission.
When the composer contains a newer draft or its undo history, Alerts can copy the recovered prompt or restore it after the composer is cleared.
An unconfirmed admission can be retried explicitly with the original request ID.
A late receipt removes any matching prompt from Alerts and preserves composer text.
The shell strip shows the working folder when space permits and derives **Share output** from the current sharing state. The strip advertises Esc while the composer owns that key.
An admission receipt preserves any history already loaded at the same or a newer position.
Input actions use the retained input identity; a display ID cannot supply a missing identity.

History targets contain the record identity and an optional display entry.
`RecordId` distinguishes retained records from display keys throughout history requests, replies, and client state.
Storage access and display formatting explicitly extract its text.
Record-text reads require a recorded identity.
Each item derives one `RetainedEntry` containing its record identity and display key.
Read requests, chunk progress, and deferred copies use this value to identify their source.
The retained-read module constructs record-text requests and tracks their byte offsets.
Automatic reply completion uses the same item lookup as explicit reads.
Tool history carries its tool name independently of its label, and its host `summary` supplies the header and request detail.
Changing a label cannot change how a tool Call is presented, and no client code branches on a tool name.
The client formats tool arguments and results with one generic formatter.

List selections use page and slot identities, independent of terminal widget keys.
Composer controls have explicit identities for focus-dependent behavior.
Terminal keys encode these identities only where the client connects to the terminal framework.

Session filters and provider kinds use explicit cases.
Configuration text and protocol strings convert to these cases at their boundaries.

The settings panel keeps one active inline editor for Session or Global text fields. Covering the panel preserves that editor, including its cursor and undo history.
An inline default edit starts from the saved settings version shown when it opens.
A refused save preserves the editor. Pressing Enter again uses the latest version the panel has read.

Conversation state, retained-item reading, and active panels stay independent.
The client derives surface layout from terminal size.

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
Pending requests retain only additional client context, including message origin and settings destination.

Unconfirmed answers come from pending requests, independently of the current Session question and active panel.
Closing a panel or resolving the shared question cannot retire an unconfirmed request.
Retained-read rules own chunk progression, validation, and deferred copying.
The coordinating transition composes these rules and returns effects.

History parts retain the shared `HistoryPart` type through presentation.
App supplies retained text ranges as `RecordTextSlice`.
Owning operations validate required fields, byte lengths, and completeness before client state accepts a response.
Readers consume typed text replies from Protocol.

Session lists use `SessionPage`, with a `SessionSnapshot` and ordering fields for each row.
Capability queries return `CapabilityPage`; rename receipts identify their Session.
Transport decoding validates these values once, before request matching and client state changes.
Views read typed records and preserve accepted page order during live updates.

Settings use `SettingsRequest` and `SettingsSnapshot` from the operation boundary through client state.
Panels read these values directly; they do not reinterpret settings JSON.
[Settings operations](../../../docs/client.md#settings) defines edits, validation, and failure behavior.

Config and the Model picker request a versioned settings snapshot while connected. Config groups Session, Global, and Avatar rows and filters across visible groups. Closed-choice rows send the same typed choice step for Enter, Space, click, and Right. Left steps back. The focused Avatar row can report live renderer status and supports local edits while disconnected. The Model picker stages reasoning effort locally. Enter applies the model and effort through the existing Session binding or draft edit. It also attempts a versioned default save while connected when settings are available and no global write is pending. Tools renders the Session allowlist over the host catalog and uses the latest pending selection when applying another toggle.

The snapshot holds one active panel and a stack of covered panels with their focus.
Opening a panel covers the current panel. Back restores the covered panel's editors, list positions, scroll, and focus.
Status opens on the tab switcher. Config opens on Filter. **Avatar** and **Avatar: Display** open Config at the respective setting. Switching tabs replaces the active panel and focuses the new tab. Down from the Config tab reaches Filter and then the settings list. The Model picker opens on the list. Tools and the path picker return to their originating Config row. Closing an inline editor returns to its list. Reopening a dismissed browser starts a fresh search.
The Resume browser filters loaded entries immediately. Enter sends the same text query to the host, and the accepted cursor belongs to that query. Both match title, excerpt, ID, and working directory. The statusline opens a separate alert listing and preserves the browser it covers.
Status reads the selected Session, client connection, and effective settings snapshots. It shows applicable diagnostics and recovery actions. Notice text and recovered drafts use selectable readers.
Opening the visible Question panel refreshes its question in place.

A panel's local scope keeps queued gestures and request supersession tied to the panel that initiated them.
Each read response matches the originating panel's request ID, including when the panel is covered.
Controls accept gestures from the active panel. A compound gesture can close its panel and then copy the selected content.
Reference pointer activation uses the displayed row. Keyboard activation uses the current selection.

Config validates the active field and sends a versioned edit when an inline edit, choice step, or file or folder selection changes a global default. The Model picker saves the model and effort in a single versioned request.
The client admits one global write at a time. The backend validates the resulting configuration and its expected version.
A successful write updates the saved snapshot in active and covered configuration panels and retires their older reads.
A failure reports its own feedback and leaves independent reads in flight.
An edit opened while a write is pending remains in its panel and can be submitted when that write settles.
Reconnect refreshes host facts without resending a write.

A path picker covers the Config panel that opened it. Its state holds a typed field, the directory tree, and back and forward history. The transition allocates an ID for each asynchronous metadata read. Replies match that ID before updating a listing, and a selection applies only while its picker is active. The runtime owns one worker with a single queued request and cancels the active read when superseded or dismissed. Listings inspect up to 512 entries per folder plus a truncation probe and a selected-file lookup. The tree expands up to 12 folders inline and never expands a directory link. Confirm and cancel use the existing covered-panel return path. Confirm submits the selected path through the owning setting's existing binding or save operation. Browsing itself makes no host requests.
The tree projects a typed parent row above the filesystem entries when the name filter is empty and a parent exists. Enter and click dispatch the same row action. The picker restores an existing highlight when available and otherwise selects the first real entry, falling back to the parent. The action bar and status line keep their geometry above the tree as reads and selection change.

Client actions construct typed requests directly, and the transition allocates their request identities.
Request construction does not round-trip through JSON.
Protocol encoders compose fresh JSON nodes and serialize the complete message at the transport boundary.
History reads derive their record, field, and range from the pending protocol request.
Record-text reads retain the display target so a reply can verify the originating item even after the selected Session changes.
Successful history responses pass concrete slice types to readers.
Reply matching compares the reply kind with the pending request case.

Each pending read has a typed purpose that owns its display item, source identity, and requested byte offset.
Callers pass the purpose directly. Request supersession and feedback ownership compare typed operation keys.
The captured operation supports result matching and explicit retry.

Pending requests also own supersession within each operation and source.
Session metadata, capability queries, draft defaults, and request feedback use that ownership instead of separate request tables.
Superseded receipts still retire their requests.
They cannot replace current query results or feedback.

Feedback stores unresolved conditions. Each condition retains a separate occurrence identity for dismissal and repeated reports.
Capability loading and recovered-message admission use explicit states.
Metadata views derive failures from those conditions; an accepted Session snapshot resolves the corresponding failure.
Panel responses update their originating state when the matching pending request retires.
Request identity prevents duplicate application.

The saved request cursor determines whether a list response replaces or extends its accumulated rows.
Lists do not store a separate pending pagination mode.
Session browsers retain accumulated entries with their cursor and source metadata in one accepted page value.
Accepted response handlers update browser state directly; no later pass interprets the same reply again.
Covered panels receive results through the same response path as visible panels.
Return navigation restores the saved view without applying its last response again.

`FocusReturn` holds the originating surface, the omni-palette origin, and the bookmark for a revealed search result.
The search panel stays on the covered stack while the conversation shows the result.
Returning to Search restores the panel, the reader's previous bookmark, and its expanded items.
Changing a working directory clears path candidates for that conversation.

The host validates request arguments; App decodes reply fields before the client consumes them.
The client checks only what depends on its own state: the reply kind matches the pending request,
and a continuation extends the page and cursor that the owning panel still holds.
Invalid responses finish with an error and preserve accepted data.

Transitions record failures and progress explicitly. Displayed notices are derived from that feedback.
The snapshot does not store a separate notice cache.
Command output display and copying share one range-selection rule. Malformed coordinates produce unavailable output, without replacing the source text.

Response validation failures retain the request identity and originating Session until a successful retry resolves them.
Feedback owners use typed operation and source keys. Internal routing does not serialize or hash these keys.
Content fields own separate feedback, so independent failures remain visible.
Repeated requests for the same source share retry ownership; superseded responses cannot clear newer failures.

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

Clipboard writes and preference saves run outside the loop. The committed snapshot's pending clipboard and preferences operations provide single-flight admission.
The client reads the avatar's `model` and optional `display` from `tui.json` at startup and reports a load failure as a notice.
It saves validated edits atomically. Display applies to the current renderer. Changing Model replaces it, and clearing Model detaches it.
The worker derives authored secondary physics from the PMX and applies it over the procedural pose.
Completion returns to the loop with its originating operation identity. A successful preference save clears any startup preference error.
The UI loop starts and replaces the avatar view. When the renderer fails, the loop detaches the view and reports the failure. The UI uses its normal frame interval throughout.
Detached views are disposed in the background, and cleanup failures appear as client notices.
Focus feedback coalesces and commits before preparing the next frame.
Frame preparation only reads that committed snapshot and returns an explicit layout commit.

The host supplies terminal interaction and layout measurements without replacing the complete client interaction state.
Tui selects semantic focus from the available controls.
The terminal host applies that selection through internal terminal primitives.
`PanelControlKey` encodes semantic button, tab, editor, list, and reader identities at that boundary.
Panel lists and key-value tables carry value text and tone separately so labels and displayed values can vary independently of focus and styling.

Panel views compose elements from the displayed snapshot. A control dispatches a gesture scoped to that panel. The transition checks the active scope once and applies the actions in order.

`TerminalClientView.render` composes a frame from the snapshot, terminal size, palette, pulse, and optional avatar renderer. Bindings emit typed actions. Layout preparation collects panel readers for the host to commit. Reader gestures use the current committed reader to verify that the source at the rendered coordinates still matches.

`ClientComposer` derives composer eligibility, omni-palette visibility, and geometry from the committed snapshot.
Input routing, reader reconciliation, and frame composition use these same rules.
Editor measurement reserves the two prompt cells and the insertion cursor.
Layout reads the follow flag without materializing hidden transcript content.
Composer focus identifies the editor, separately from adjacent buttons in the same region.

`TerminalClientView` measures drawers within the conversation pane and anchors them below a full-width divider. The remaining height belongs to the transcript, starting at row zero. The composer and drawers use the full terminal width. When the avatar is active, its rendered image occupies the entire terminal below that UI.
Frosted surfaces dim only their arranged bounds and preserve the underlying image when default-background controls fill their area.
The terminal draw passes these same scrim bounds to the graphics worker. The worker blends the raster before encoding and the terminal frame writer composites the overlay text.
The empty conversation skips its reading canvas so the center remains bright and pointer gestures reach the backdrop.
An explicit overlay toggle switches to camera focus and the one-row restore hint.

`ClientBottomPane` composes the horizon, composer, and supporting status row. `ClientChrome` derives the horizon metrics, badges, permission label, and workspace label.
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

The composer binds `?` to the Help drawer while chat input is empty and both drawers and the command menu are closed. The text dispatcher stops a batch before a bound key and resolves it against the updated focus and editor. The editor inserts question marks within drafts and bracketed paste literally. The Help reader uses the binding table to show the common shortcuts.

Ctrl+R opens the prompt history drawer from the composer. Its page owns the filter and list selection. The transition resolves the selected match against the current conversation's input history and fills the draft. Alt+P opens the model picker. Shift+Tab dispatches permission cycling from the composer and conversation when panels and the palette are closed. Open panels keep their normal previous-control binding.

Route decoded terminal input in order. Apply focus, dismissal, and mode changes
before the next key in the batch. Synchronous input follows the same commit
rules as backend events. Combine ordinary text into one edit only when it is
equivalent to sequential grapheme insertion. End that text run at a binding,
focus change, or mode change. Custom handlers remain sequential unless they
explicitly permit combined input.

Process input in bounded slices. Yield to the frame scheduler between slices.
Keep pending input ahead of later events. Frames must not depend on an empty
event queue.

Submission captures the conversation, draft revision, and text.
Local acceptance moves them into pending state and clears that editor revision.
Local refusal preserves the draft. For later rejection or unknown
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
editor.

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
A standalone client's exit shuts down its host.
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

The UI loop reports active terminal input to `TerminalClientRuntime` before dispatch.
The runtime forwards it to `AvatarView`, which uses the current animation time to publish a wake transition.
Snapshot changes update the same render inputs for drafts, panels, and agent activity.
The renderer derives inactivity sleep from the published deadline independently of terminal redraws.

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
| diff | Keep diff signs visible and color additions and removals. |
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

Transcript layout, client state, and panels are grouped under [Transcript/](Transcript/), [State/](State/), and [Panels/](Panels/).
All Tui source files use the `Galatea.Tui` namespace.

Pagination comes from each saved request. Response handlers update accumulated entries and their cursor together; navigation restores existing state.
The active panel and covered stack hold browser results and transient field editors.
Request supersession and feedback use typed operation keys.
Settings commits the current field against the displayed version.

| files | responsibility |
|---|---|
| [ClientTransition.fs](ClientTransition.fs) | Route events and page gestures, then combine state changes with navigation, Git refresh decisions, and presentation updates. |
| [ClientItems.fs](ClientItems.fs), [RecordProjection.fs](RecordProjection.fs) | Define the display items and Calls the client derives, and derive them from stored messages and tasks. |
| [ClientIdentity.fs](ClientIdentity.fs) | Define page kinds, setting fields, panel/omni control focus keys, and local states. Keep display labels separate from their identity. |
| [ClientModel.fs](State/ClientModel.fs) | Define the client snapshot, actions, effects, and local value rules. Share exact output selection between display and copy. |
| [ClientEditors.fs](State/ClientEditors.fs) | Own the shared editor store, typed field scopes, panel actions, saved-default confirmation, and page-editor lifetime. |
| [ClientConversations.fs](State/ClientConversations.fs) | Own conversation lookup and merging of local, delivered, and retained items. Preserve exact content under source identity. |
| [ClientShell.fs](State/ClientShell.fs) | Project shell output into display entries and sourced message content without accessing global client state. |
| [ClientRequests.fs](State/ClientRequests.fs) | Allocate request identities, match responses, supersede requests, and assign feedback ownership. |
| [ClientReads.fs](State/ClientReads.fs) | Own retained reads, chunk progression, source validation, and deferred copying. |
| [ClientFeedback.fs](State/ClientFeedback.fs) | Track unresolved conditions and derive displayed notices. |
| [ClientState.fs](State/ClientState.fs), [ClientDrafts.fs](State/ClientDrafts.fs), [ClientNotifications.fs](State/ClientNotifications.fs) | Share snapshot queries and request helpers, manage draft admission and recovery, and apply backend notifications. |
| [ClientActions.fs](State/ClientActions.fs), [ClientSettingsActions.fs](State/ClientSettingsActions.fs) | Update Session and panel state, drafts, interaction modes, and settings. Call domain functions directly for nested state changes. |
| [PathPicker.fs](PathPicker.fs), [ClientPathPicker.fs](State/ClientPathPicker.fs), [PathPickerPanel.fs](Panels/PathPickerPanel.fs) | Define settings path targets and tree projection, apply correlated read results, and present local browsing controls. |
| [ClientNavigation.fs](State/ClientNavigation.fs) | Manage focus and restore it when returning to a covered panel. |
| [ClientComposer.fs](State/ClientComposer.fs), [ClientBottomPane.fs](ClientBottomPane.fs) | Share composer eligibility and geometry across input and presentation. Compose the horizon (`composer:horizon`), composer, and supporting status (`footer.supporting`) without host resources. |
| [ClientPresentation.fs](ClientPresentation.fs), [ClientChrome.fs](ClientChrome.fs) | Consume explicitly changed conversation targets, project compacted history summaries to `TranscriptKind.Compacted`, and prepare the current frame's reader layouts. Derive context and token metrics, Session badges, workspace and permission labels, child Sessions, and activity. |
| [ClientEffects.fs](ClientEffects.fs) | Use App's injected communication interface. Serialize connection sends and report completion. |
| [ClientGit.fs](State/ClientGit.fs), [UserShell.fs](UserShell.fs) | Read local branch metadata and run client-owned noninteractive commands with bounded capture and cancellation. |
| [TranscriptTypes.fs](Transcript/TranscriptTypes.fs), [TranscriptSummaryLayout.fs](Transcript/TranscriptSummaryLayout.fs) | Define transcript entries (including `Compacted`), source positions, row geometry, and semantic summary layout. |
| [TranscriptMarkdown.fs](Transcript/TranscriptMarkdown.fs), [TranscriptLayout.fs](Transcript/TranscriptLayout.fs), [CodeHighlight.fs](Transcript/CodeHighlight.fs) | Classify Markdown, highlight code, enforce the `74`-column prose measure, and lay out active 4-line / completed 1-line dynamic audit spines, compacted seams, or appended content. |
| [Transcript.fs](Transcript/Transcript.fs), [ToolPresentation.fs](ToolPresentation.fs) | Track source-based selection and reading positions while excluding compacted seam decoration from copy text. Present tool results. |
| [ConversationView.fs](ConversationView.fs), [TerminalPanels.fs](Panels/TerminalPanels.fs) | Compose the conversation (including zero-state Braille oscilloscope, rewind timeline scrubbing, and user/subagent markers) and dispatch panel variants to their views. |
| [PanelContracts.fs](Panels/PanelContracts.fs), [PanelControls.fs](Panels/PanelControls.fs) | Define frame inputs, page-owned controls, semantic row styling, and source readers. |
| [SessionsPanel.fs](Panels/SessionsPanel.fs), [HistorySearchPanel.fs](Panels/HistorySearchPanel.fs), [PromptHistoryPanel.fs](Panels/PromptHistoryPanel.fs), [ReferencePanel.fs](Panels/ReferencePanel.fs) | Present Sessions, conversation search, prompt history, and reference browsers. |
| [LocalPaths.fs](LocalPaths.fs) | List local path candidates for `@` completion and handle settings picker metadata reads in `PathPickerIO`. |
| [QuestionPanel.fs](Panels/QuestionPanel.fs), [RewindPanel.fs](Panels/RewindPanel.fs), [RenamePanel.fs](Panels/RenamePanel.fs), [ClosePanel.fs](Panels/ClosePanel.fs), [LeavePanel.fs](Panels/LeavePanel.fs), [ItemPanel.fs](Panels/ItemPanel.fs), [SettingsPanel.fs](Panels/SettingsPanel.fs) | Present inline docked gates (`Question` with bare-digit-guarded user-mode approval interlock, in-place `Rewind` with turn-scoped fork, `Rename`, `Close`, `Leave`), retained-item readers, and configuration state without owning editor storage. |
| [ModelPickerPanel.fs](Panels/ModelPickerPanel.fs), [ToolsPanel.fs](Panels/ToolsPanel.fs), [CallPanel.fs](Panels/CallPanel.fs) | Present model and effort choices, the Session tool checklist, and structured execution facts. [StatusPanel.fs](Panels/StatusPanel.fs) and [NoticePanel.fs](Panels/NoticePanel.fs) present Session status and unresolved notices alongside the other focused panel modules. |
| [CommandAvailability.fs](State/CommandAvailability.fs), [CommandCompletion.fs](CommandCompletion.fs), [CommandSuggestions.fs](State/CommandSuggestions.fs), [ConversationLinks.fs](Transcript/ConversationLinks.fs) | Define command prerequisites and suggestions. Interpret web and file-location links. |
| [TerminalLayout.fs](TerminalLayout.fs), [TerminalTheme.fs](TerminalTheme.fs), [ElementExtensions.fs](ElementExtensions.fs) | Define zero-modal responsive screen geometry (full-terminal avatar backdrop and `PanelSurface` cases `DockedGate`, `BottomSheet`, and `ReferencePopup`), native-background semantic foreground palettes (`SecondaryAccent`, Phosphor Teal `Selection`, ANSI 16 fallback when `OSC 11` is absent), and fluent element configuration. |
| [ClientPreferences.fs](ClientPreferences.fs), [ClientClipboard.fs](ClientClipboard.fs), [TerminalKeys.fs](TerminalKeys.fs), [TerminalInput.fs](TerminalInput.fs) | Load and save client avatar preferences in `tui.json` and run clipboard helpers. Define the fixed key bindings and normalize terminal key aliases. |
| [AvatarInteraction.fs](State/AvatarInteraction.fs), [OscilloscopeView.fs](OscilloscopeView.fs), [AvatarView.fs](AvatarView.fs) | Update snapshot-owned avatar controls, project Session choreography, and render the CPU fallback and optional GPU stage. |
| [TerminalClientRuntime.fs](TerminalClientRuntime.fs) | Own the current snapshot, connection, active-only 100 ms pulse timer, and running effects. Commit events and coordinate resource shutdown. |
| [TerminalClientView.fs](TerminalClientView.fs), [CommandCard.fs](CommandCard.fs) | Compose the frame from snapshot and render inputs. Render the composer, panels, transcript, avatar stage, and command cards for slash commands and the omni-palette. |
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
