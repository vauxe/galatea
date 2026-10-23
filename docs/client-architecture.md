# Client architecture

This document defines shared client communication, interface responsibilities, state ownership, and terminal rendering.
[Implementation status](status.md#client-architecture) records the implementation
and remaining gaps.

For transition changes, read [state ownership](#state-and-module-responsibilities).
For new I/O, read [effects](#event-processing-and-effects).
For frame changes, read [rendering](#rendering).
[Client protocol](client.md) defines wire contracts.
[Terminal client](terminal-client.md#scope) defines the required workflow and optional extensions.
[Client acceptance](client-acceptance.md) defines verification requirements.

## Shared communication

App supplies the terminal and script interfaces with the same communication operations.
These operations own local endpoint discovery, the access key, pooled HTTP requests, and NDJSON event subscription.
They bound message I/O, reconnect event streams, and associate responses with pending requests.
Protocol owns wire types, request construction, codecs, and framing.
Capability pages share `CapabilityEntry` and `CapabilityPage` across App and Tui.
Protocol rejects malformed pages before Tui updates accepted entries. Rendering reads typed entries without parsing JSON.
Tui selects a typed `RequestOperation` and supplies its data.
The decoded request retains its operation type through backend dispatch.
Clients construct `ControlRequest` values directly. JSON control decoding occurs only at the inbound wire boundary.
The encoder writes the request kind, identity, and operation field.
Goal requests carry a typed definition and an expected revision through backend dispatch.
Fixed history reads carry typed queries and byte ranges. Response ownership uses those values without reading saved wire fields.
Other operation handlers validate their data fields.
HTTP passes decoded requests directly to the backend handler, which returns one response.
One backend request boundary converts handler failures into responses with the original request identity.
Event subscription has a separate initial-snapshot callback.
Protocol defines response matching by request identity and response kind.
HTTP, the script relay, and Tui use those shared rules.
Tui ignores mismatched responses before updating requests, feedback, or navigation.
Tui accepts injected communication functions whose signatures use Protocol types.
The interfaces choose requests and consume responses and events.

```text
terminal / script -> shared HTTP client -> POST /request -> backend
                                       <- GET /events  <- backend
both clients act for the same user on the same machine
```

The terminal interface owns interaction state, presentation, and local user actions.
The script interface converts input, writes output, and waits for pending requests before exit.
[Client protocol](client.md#one-protocol) defines output and exit conditions for single and multiple requests.
Backend admission and execution use the same rules for both interfaces.
Local editing, navigation, and rendering remain independent of network I/O.
Responses and events can arrive in either order; state updates match their request and record identities.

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
decisions, and presentation reconciliation. The caller supplies terminal
dimensions explicitly. When the client accepts a shell command, the same
transition records its history and returns the process effect.

Composer edits, input-history navigation, and submission use the same transition.
Submission allocates identities from state and clears a draft only after local acceptance.
Reference searches return delay effects. Their result events carry the editor identity, revision, query, and originating conversation.
The transition rejects stale delay events before sending a search.

| state | owner |
|---|---|
| execution facts: work, outcomes, authority, budgets | Runtime owns these facts. Clients hold display copies. |
| selected Session, active view, picker, pending requests, user processes | Each client owns its local state. |
| drafts, references, editor cursor/selection/undo, filters, pages, details, focus, reading anchors | The originating conversation or control owns these values in the client snapshot. |

Editors and readers expose immutable values from the client snapshot.
The active work view and temporary picker are independent.
Opening a picker over a file preserves the file view. The client derives layout
from size.

Several clients can inspect one Session with independent local state. One client
can manage many Sessions. Switching views or quitting does not stop admitted
execution. Accepted controls change shared facts. Selection and clipboard data
stay local and never become agent requests.

Clients access backend facts only through Protocol. Notifications update their
source Session. Query replies must also match their request `id`.
Context refusal notifications and retained history share the same Input identity and position.
Clients retain these notices in their source conversation, including when another conversation is selected.
Other runtime diagnostics retain their Session identity through Protocol and feedback handling.
Session snapshots also own goal state; clients do not reconcile a second goal-notification path.
Keep the active history read separate from the latest requested jump.
Repeated jumps replace the pending target. After the active read succeeds or
fails, the client processes that target.

Disconnecting or rebinding clears pending navigation.
The [stream lifecycle](client.md#outbound-objects) defines provisional text and
confirmation.

## State and module responsibilities

Keep one snapshot with received facts, history, conversation interactions,
client navigation, and pending-operation identities. Group these values by
lifetime. Switching a Session changes navigation without rebuilding that
Session's interaction state.

`ClientSnapshot` holds that snapshot. Focused modules operate on the same immutable value.
Conversation rules own source identity and history merging. Request rules own correlation, supersession, and feedback ownership.
Retained-read rules own chunk progression, validation, and deferred copying.
The coordinating transition composes these rules and returns effects.

History parts retain the shared `HistoryPart` type through presentation.
Protocol decodes retained text and content ranges into `RecordTextSlice` and `ContentSlice`.
These decoders validate required fields, byte lengths, and completeness before client state accepts a response.
Views use typed content slices without reading JSON fields again.
Workspace previews and diffs use `WorkspaceText` after protocol and request validation.
Each panel or reader owns its typed content; the shared browser model has no preview or diff copy.
Validation precedes state changes and saved-panel navigation updates.
Diff continuations append only to their matching owner's snapshot.
Reader actions and context actions share capture-source construction.
Each pending read has a typed purpose that owns its display item, source identity, and requested byte offset.
Result handling uses those captured values. The saved wire request supports transport and retry.
Pending requests also own supersession within each operation and source.
Session metadata, capability queries, draft defaults, and request feedback use that ownership instead of separate request tables.
Superseded receipts still retire their requests. They cannot replace current query results or feedback.
Feedback stores unresolved conditions. Metadata views derive failures from those conditions; an accepted Session snapshot resolves the corresponding failure.
Goal editing stores its mode and base revision. The current Session snapshot determines whether that draft needs review.
Submission sends the reviewed revision. A server conflict preserves the draft for review.
Panel responses update their originating state when the matching pending request retires.
Request identity prevents duplicate application.
The saved request cursor determines whether a list response replaces or extends its accumulated rows.
Lists do not store a separate pending pagination mode.
Covered panels receive results through the same response path as visible panels.
Return navigation restores the saved view without applying its last response again.
Panels and Settings use one navigation stack, with each frame retaining its Session, panel, and focus.
A Settings frame bounds panel returns. Closing Settings discards frames above it and restores its saved view.
Saved panels use the same response ownership and directory-request reconciliation as visible panels.

Directory requests retain their owning panel until completion or dismissal.
After navigation, the client retires directory requests whose panels have no current or saved view.
This rule covers every exit path and preserves requests from covered panels.
Refreshing the same panel and directory retires its superseded request.

Changing a working directory retires that conversation's workspace requests and clears its workspace views, including saved panels.
Changing back does not restore retired requests.

Protocol validates workspace page and capture fields before the client consumes them.
The client checks each page against its requested path, cursor, limits, and previously accepted version.
Capture validation checks source identity and byte counts before adding a draft reference.
Invalid responses finish with an error and preserve accepted data.

Transitions record failures and progress explicitly. Displayed notices are derived from that feedback.
The snapshot does not store a separate notice cache.
Command output display and copying share one range-selection rule. Malformed coordinates produce unavailable output, without replacing the source text.

Response validation failures retain the request identity and originating Session until a successful retry resolves them.
Capture sources and content fields own separate feedback, so independent failures remain visible.
Repeated requests for the same source share retry ownership; superseded responses cannot clear newer failures.
Preview versions and captured text do not change that ownership.
Local validation belongs to its action. Retrying that action replaces its validation without clearing unrelated conditions.

| responsibility | boundary |
|---|---|
| state transitions | Decide delivery, navigation, editing, admission display, and result acceptance. Return a snapshot and effects without device or process access. |
| presentation | Convert transcripts, command availability, and screen composition into elements and typed actions. |
| effect execution | Use shared communication for backend I/O. Own user processes, tasks, cancellation sources, clipboard, and preference I/O. Accept explicit targets and values. Return result events. |
| terminal primitives | Decode input, resolve focus, arrange controls, and draw frames. These primitives know no Session or protocol semantics. |
| client composition | Connect startup and shutdown components. Do not define conversation or focus policy here. |

Focused transition functions share the snapshot and effects through one entry
point. They create no independent stores or event buses. Focus restoration and
draft recovery are transitions. Search reveal, return, reference entry, and dismissal use explicit actions.
The host supplies terminal interaction and layout measurements without replacing the complete client interaction state. Tui selects semantic focus from the available controls.
The terminal host applies that selection through Terminal primitives.

`ClientComposer` derives composer eligibility, completion visibility, and geometry from the committed snapshot.
Input routing, reader reconciliation, and frame composition use these same rules.
Editor measurement reserves the two prompt cells and the insertion cursor.
Layout reads the follow flag without materializing hidden transcript content.
Composer focus identifies the editor, separately from adjacent buttons in the same region.

`ClientBottomPane` selects contextual hints and composes the composer, controls, and footer.
It receives explicit action callbacks and owns no connections, processes, or mutable state.
The terminal host connects those actions to transitions and resources.

Tui owns semantic styles and shared compositions for pickers, activity,
notices, and hints. Terminal owns generic editing, selection, layout, and
drawing primitives. Add a primitive only for a concrete interaction.
Extract reusable transitions when actual clients can share them.

## Event processing and effects

The client applies each event within one serialized boundary.
It reconciles affected interactions, commits the snapshot, and then schedules
effects. During the commit, do not expose intermediate state or dispatch events
recursively. Allocate request identities from state. Capture external values
at initialization, or supply them as event data.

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
admission, follow [Input and Session controls](terminal-client.md#input-and-session-controls).
An effect uses its captured target, regardless of the Session visible when the
effect runs.

Use one ordered protocol sender. Do not block state processing on I/O.
Bound pending work. If capacity is unavailable, refuse the operation before it
starts. Message admission capacity includes all conversations, deferred messages,
and messages written without acknowledgement. A write does not release a slot;
a receipt or rejection does.

Accepted messages awaiting model output do not occupy admission slots.
Moving a deferred request consumes no extra slot. Explicitly retrying an
unconfirmed identity also consumes no extra slot. At capacity, preserve the
editor and references.

Apply backpressure to incoming data while keeping input and shutdown responsive.
Combine only adjacent deltas with the same Session, turn, Attempt, and output
kind. Preserve their text order. Do not combine deltas across admission,
completion, interruption, or failure events. Never discard those events.

Each asynchronous result carries its operation and original target.
It also carries the versions of each draft, picker, selection, or connection that it uses.
Reopening a picker does not make an old result valid.
Stale local results can retire their operation. They cannot change another
draft, selection, or focus. Old connection failures cannot mark a replacement
connection as disconnected.

Backend facts update their source Session even when that Session is hidden.
Query responses and events use the same [Session snapshot versions](client.md#outbound-objects).
After reconnection, refresh cached Sessions, including ended ones.
A cancellation request does not confirm cancellation. Connection failure does
not prove execution state. On disconnect, label facts as last known.
Mark unfinished output as possibly incomplete.
Restore unacknowledged input with an admission-unknown notice.
Do not replay it automatically.

The effect executor observes failures from local effects. During shutdown, it
refuses new effects, cancels cancellable work, and releases owned resources.
Noncancellable OS work must not delay terminal restoration indefinitely.
That work must not change a closed client. Cancelling I/O neither undoes admission nor
proves that an external action had no effect.

## View preparation

Prepare each frame from one committed snapshot and terminal size.
Return the updated editor viewport, resolved focus, and reader layout.
Commit these values together before drawing. This commit stores view state only.
It runs no transition, executes no effect, and requests no other frame.
A focus change that affects client policy becomes an event after the frame.
Hit regions and cursor belong to
the presented snapshot. Pointer events use that snapshot's geometry.
Editor gestures must not overwrite newer accepted text with an old frame.

Preparation never sends requests, copies text, or starts processes.
Drawing cannot repair state. Reconcile only affected conversations and controls.
Keep reconstructible caches separate from authoritative text, source anchors,
and selections. Cache eviction must preserve those values.

Use the shared frame scheduler to merge invalidations and schedule frames for all views.
Set cache limits from long-history memory and reflow measurements.

Keep stream and range-read fragments as immutable segments until needed.
A revision can cache its full string. An append must not retain earlier complete
string copies. Completion and replacement follow protocol identity rules.
Index entries and row ranges for each presented revision.
Resolve metadata and materialize cells only for visible rows and columns.

Cursor movement uses adjacent source boundaries. Copying visits each selected
range once. When data arrives, validate cursor and source lifetimes, even if
full projection is deferred. Shared append ancestry can preserve selection
without flattening every revision. This includes appends that complete a trailing
grapheme. Replacement must check unpresented appends and must not restore a lost
selection.

Readers share a glyph cache with a byte budget. Retain compact source geometry,
style runs, and exceptional display text. These values let the client rebuild
evicted cells without parsing an entire entry. For long lines, materialize only
the requested cells. Reflow need not parse every evicted entry.

The glyph budget does not bound loaded source or all geometry.
Dropping caches preserves snapshots, offsets, selection, and scrolling.
[Acceptance tests](client-acceptance.md#tests) cover commit ordering, stale
results, and bounded effects. They also check that repeated drawing changes
neither state nor effects. Real terminal window acceptance has a separate record.

## Rendering

Each frame is a cell grid. Cells contain graphemes, wide-grapheme continuations,
styles, and optional links. Compare each frame with its predecessor.
Write only changed cells. If the terminal supports synchronized output, write
these cells as one update.

View preparation derives the frame, cursor, and pointer regions from the
snapshot and terminal size. The focused editor's cursor marks its insertion
point for the terminal's input method editor (IME). Layout, cursor placement,
hit testing, and output use one width rule. Qualify that rule against actual
CJK, combining, emoji, and ambiguous-width rendering for each terminal and font.

Drawing performs no I/O. The frame scheduler combines invalidations and lays out
batched stream updates together. It draws nothing while idle. Tool lifecycle
updates change existing entries. They do not show incomplete argument JSON as
prose. Streaming shows output and visible reasoning without exposing live request
context.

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

Layout retains a stable prefix and a replaceable tail. Stability permits reuse.
It proves neither a commit nor history authority.

Cache by identity, revision,
and width. Apply the theme when drawing. Source dependencies, including late
reference definitions, move the reusable boundary back. Completed items retain
their layout until a relevant change occurs.

Plain paragraphs without inline Markdown syntax can reuse earlier rows.
They rebuild the final grapheme and row. An open, unhighlighted, top-level code
fence can append geometry for its final line. Both optimizations require proof
that the source only appended and its Markdown interpretation did not change.
Otherwise, parse normally. As fragments grow, joined geometry retains indexed
access and glyph eviction.

A height-only resize changes the viewport and reading anchor without reflowing
content. Changes to width, text, or symbol geometry recompute affected content.
Separate width-independent parsing and character measurement from row geometry.
Use immutable slices to avoid copying cells for every width.
Materialize cells for drawing, inspection, or copying without exposing mutable
backing arrays.

After source invalidation, the client can defer layout until a frame or action
needs geometry. Map rows to original source or independent generated regions
for copying and reflow. The editor's cursor and undo state remain independent
of conversation redraw.

While table columns can widen, keep the growing table in the replaceable tail.
Use the same rule for incomplete links and fences whose interpretation can change.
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
| background and foreground colors | Auto derives text and surface colors. | Keep terminal-default text and surfaces. Use named ANSI semantic accents. Explicit appearance choices remain available. |
| color depth | Use 24-bit color. | Map to 256 or 16 colors. Keep diff signs. |
| synchronized output | Write each frame as one update. | Write frames directly. |
| enhanced keyboard reporting | Distinguish chords such as Shift+Enter. | Keep the documented default keys. |
| color-scheme change reports | Follow light or dark switches while running. | Keep startup colors until restart. |

Basic operation never depends on an enhanced capability.
The client disables capabilities known to fail in the detected terminal or
multiplexer.
