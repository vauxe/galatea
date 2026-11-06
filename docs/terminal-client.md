# Terminal client

Workspace browser and capture rules apply only when those optional features are enabled.

This document defines how people compose messages, read output, inspect work,
and control Sessions in the terminal client. It is an interaction design contract.
[Implementation status](status.md#client-architecture) records client gaps and real-terminal acceptance limits.

Start with the [user journey](#user-journey) and [screen](#screen) for the
overall interface, or [keys and commands](#keys-and-commands) for keyboard
behavior. Use [Client protocol](client.md) for protocol fields. Use [Client
architecture](client-architecture.md) for state and rendering boundaries.
[Client acceptance](client-acceptance.md) defines tests and real-terminal
checks. For instructions to run the application, use [README](../README.md).

Choose a task to find its interaction rules:

- Compose and send: [input and Session controls](#input-and-session-controls),
  or [local shell commands](#user-shell-commands).
- Read and search output: [reading and updates](#reading-and-updates),
  [conversation details](#conversation-details), and [content completeness](#content-provenance-and-completeness).
- Manage work: [Sessions](#sessions), [goals and budgets](#goal-and-budget),
  and [attention and decisions](#attention-and-decisions).
- Inspect files and configure access: [workspace and review](#workspace-and-review),
  [tools and access](#tools-and-access), and [Settings](#settings).
- Select, copy, and navigate: [selection and copying](#selection-and-copying),
  and [keys and commands](#keys-and-commands).

Standalone launch runs Tui and Runtime in one foreground application.
For multiple windows, explicitly start the shared foreground host and attach TUI clients.
Clients use [interface operations](client-architecture.md#interface-operations) without accessing the writable store.
Every authorized window can submit messages and controls to the same Session.
Runtime executes that Session once and publishes updates to its subscribers.

Each window keeps its own draft, selection, and reading position.
Display connection mode and current host status.

In standalone mode, `/quit` stops Runtime and exits.
In attached mode, `/quit` disconnects this TUI.
Use `/quit-agent` to stop the connected host and all its Sessions.
Standalone `/quit` and `/quit-agent` request shutdown without waiting for pending message admission.
Ctrl+C interrupts the selected running Session through the same control path in either mode.

When creating a root Session, the interface supplies the selected working directory.
Runtime applies [admission and authority checks](client.md#inbound-objects).
Existing Sessions keep their saved settings.
[Script interface](client.md#application-lifetime) defines EOF and exit behavior.

## Scope

The required workflow is local: compose, send, inspect progress and retained results, control work, and recover after interruption.
Preserve drafts, request identities, source completeness, and explicit action targets throughout that workflow.
Provide keyboard access, selectable conversation text, copyable diagnostics, and native clipboard access on the supported environment.
Recovery actions can use Status, the action menu, or a direct command.

Arbitrary text selection in every panel, folded-paste editing, timing-based paste detection, custom palettes, and OSC 52 clipboard delivery are optional extensions.
Add them when an actual workflow needs them.
Large shell-output sharing follows the bounded behavior in [user shell commands](#user-shell-commands).
Qualify additional operating systems, terminals, and assistive technologies before claiming support.

## User journey

The client helps a person direct work, inspect progress and evidence, and resume
unfinished work. Work views identify the current Session/draft, directory,
action target, input admission, recorded activity, source completeness, and
available next actions.

Keep editing, reading, and execution independent. Inspection never commits an
action. Opening, sending, capture, configuration, and control each require
explicit acceptance.

Each event has one interaction owner. Consumed input cannot reach the surface
underneath. Navigation, failure, and background updates preserve drafts, focus,
selection, undo, and reading position, subject to source invalidation. Late
results stay with their operation, not a highlighted row. Show the outcome and
next action before long diagnostics. Model questions and plans use ordinary
conversation input and authority, without extra execution modes.

## Screen

Conversation is the default work surface. Navigation selects work. Readers
inspect objects. Use these surfaces consistently from commands, actions, and
links:

| task | surface |
|---|---|
| direct work | conversation above a full-width composer and compact footer |
| find/compare objects | fullscreen browser with search, selection, optional preview and return |
| inspect content | inline disclosure for short output; work-area reader for sustained reading |
| configure values | work-area form naming scope and explicit Apply |
| choose a value/action | compact anchored menu or inline editor |
| complete a draft | suggestions above the composer, retaining editing focus |

Work-area views leave the composer available. Fullscreen browsers cover the
composer and preserve its state. Files and Changes are filters of one browser.
Readers share reading, selection, copying and return, with content-specific
controls and provenance. Readers open only on request.

New output never replaces an inspected object. Workspace restores this Session's
last inspected item or opens its browser.

| destination | purpose and return |
|---|---|
| Conversation | startup, New conversation, Open Session; preserve editor and reading position |
| Sessions | `/sessions` or attention; Open selects work, Back preserves the original target |
| Search | `/search` in selected Session; reveal a source, then return to the same results |
| Workspace | Files, `/diff`, source links; reader returns to browser or conversation |
| Status | `/status`; inspect execution/usage/limits, follow sources, return to Status |
| Goal and budget | `/goal`, Budget, Status; inspect and explicitly control continued work/resources |
| Tools and access | `/tools`, Settings, Status; inspect, with Edit access linking to Session settings |
| Warnings | `/warnings` or a condition; inspect recovery, return without implicit resolution |
| Settings | `/settings`; scoped Session/default/interface edits, Back retains unapplied fields |
| Help | `/help`; effective keys and actions, return to origin |

Model choice, rename, completion, and item actions stay compact. Plans,
questions, and review results remain conversation content. Sessions shows
ongoing work, history, and attention. There is no separate attention dashboard.
Read-only inspection never creates an Input or model request.

The footer has one persistent context row and at most one supporting row:

| content | placement |
|---|---|
| Standalone or Shared launch mode | context row; Status and Quit describe the exit scope |
| directory, Git branch, stable Session identity | context row, directory/branch distinct; paths keep their final component |
| full model, reasoning effort, estimated context percentage | enabled by default when known and space permits; full values remain in Status |
| connection problem, unresolved attention, recovery | priority over optional fields; supporting row for actions/notices |
| activity and contextual keys | activity beside conversation work; compact status activity when hidden; contextual actions replace discovery hints |
| delivery/tool/validation/copy feedback | beside its source; global only when hidden or affecting the whole client |

Duplicate titles use stable short IDs. Identity, draft, and action target switch
together. Separate connection from execution.

Show paused, stopped, blocked, and ended states explicitly. Omit routine Idle labels and
duplicate activity that is already visible. Give identity, actual directory,
problem markers, and attention counts priority over optional telemetry.
Attention counts must remain clear without color. Use `!1` where space is
narrow.

The labelled attention action counts known affected Sessions once and labels
partial coverage. Numeric optional values are omitted as whole fields. A
visibility preference enables display when space permits. Status always shows
full values. Model clipping marks omission rather than inventing aliases.

Reasoning is separate. `Context ~62%` needs both an estimate and a configured
context window. If either is unknown, omit the percentage. Budgets/token totals
are optional, not defaults.

At twelve or more rows the supporting row stays allocated even while idle.
Recovery and notices take priority over contextual actions. Contextual actions
take priority over discovery hints.

For an empty composer, show `← Sessions`, eligible `↑ History`, and `/ commands`
where space permits. Simple symbols uses `Left` and `Up`. During execution
prefer Interrupt and the draft's later-request send hint or Sessions.

A nonempty message draft shows its effective Send key.
A local send restriction shows its reason and a Status action.
Recovery actions remain available while their buttons have keyboard focus.
Completion shows complete or run actions. Other surfaces show their return action.

Hints follow the focused surface, even when a work-area panel remains open.
A configured Left binding replaces the empty-composer Sessions shortcut.
Buttons beside the editor show their own activation hints.
Command suggestions appear only while the editor owns focus.

Do not repeat clearing, exit, or newline hints in this row. Explain these
actions at startup and in Help. Do not show an elapsed-time counter. Long paths
never take this row or create extra rows. Abbreviate middle path components.

Keep the basename and expose the full directory in Status. Replace a home prefix
with `~` only at a component boundary. A global notice uses this same row under
[priority rules](#status-and-recovery-feedback). Passive status has no keyboard
focus. Its labelled actions are separate controls.

Read Git metadata through an asynchronous local process with bounded execution.
Use the selected Session's actual directory. Refresh periodically and when the
Session or directory changes. Support linked worktrees and detached HEAD. Omit
unavailable metadata.

Match each result to its Session and directory. Do not run Git I/O during
rendering.

Use separate footer spans without bold. Use foreground color for identity and
ordinary usage. Use accent color for the model. Use secondary color for the
directory, branch, separators, and effort. Use attention color when the
displayed context reaches 80%.

Use error color at 95%. These thresholds imply no execution failure or backend
limit. Apply activity, attention, and failure colors to their labels. Connection
failure must not recolor the row. Color Off keeps labels and ordinary weight.

Startup focuses the composer. Empty conversations have no introduction or synthetic history entry.
Muted `Message Galatea` disappears while typing and is never copied or sent.
The supporting row provides contextual keyboard hints.
First admission preserves the editor and cursor.

The composer has no side border or title. With known colors, use a subtle
background. Otherwise, use horizontal top and bottom rules. Simple symbols uses
ASCII hyphens. Show the cursor and a bold prompt, or another non-color focus
cue, when the composer has focus.

An accent is optional. When focus moves elsewhere, remove the cursor and
emphasis. Preserve the draft and geometry.

At twelve or more rows, keep symmetric one-row padding or rules above and below
the text. Keep a blank row below the supporting row. One-line composer plus
context, supporting row and outer margin occupy six rows.

If required controls leave fewer than four work rows, remove the outer margin first.
Then remove both input padding rows together.
In shorter windows, omit both padding rows and the outer margin.
Retain the supporting row for nonempty drafts, references, contextual actions, notices, and send restrictions.

Input remains editable during setup/recoverable configuration failure. Explain
why Send is unavailable. Link to Settings and label demo mode. Saving does not
establish readiness. Setup and opening saved state never submit drafts.

Settings returns to its origin. `Back to conversation` names a separate
destination.

Interface labels and notices use English. The client preserves the language of
user and model content. Auto follows terminal background, including
transparency, with capability fallbacks. Use one-cell margins, blank message
separators, unboxed text, and single-line borders only where enclosure is
needed. Known-color code/menus may use subtle fills.

```text
> Investigate the login failure.

• I will check the authentication path.

  Read · src/Auth.fs · 128 lines
  └ File content...

  running · Run · login tests
  └ Checking session restoration...

• I found a race in session restoration.

> █ Message Galatea

~/project · git:main · Fix login · gpt-6-luna · medium · Context ~62%
Esc Interrupt · ← Sessions

```

The example uses the effective bindings for the current focus. Recovery actions
take precedence when they are needed.

### Visual roles and shared components

Each visual role combines text, markers, emphasis, and theme colors. Its meaning
must remain clear with a reduced palette or with Color Off:

| role | presentation |
|---|---|
| primary and secondary content | Use foreground text for content. Use bold and accent color for headings and strong emphasis. Use readable muted text for supporting information. Do not depend on terminal dimming. |
| focus | Mark the focused control through emphasis or a marker, and show the composer's cursor and prompt. Hover alone does not establish focus. |
| list selection | Use a stable marker and highlight. Distinguish the focused selection from a selection retained in another region. |
| text selection | Highlight the selected range independently of focus and execution state. |
| activity | Place the factual state beside the work. Accent the state or indicator rather than the whole item. |
| attention | Combine amber with the recorded waiting, blocked, or unknown reason. Keep the reason discoverable when content is folded. |
| failure | Normally combine red with the failure and its reason. Cancellation and an unknown outcome are separate states. |
| success | Show a concise recorded result. Optional green conveys the result without establishing task success. |

User messages use the same surface and styling rules as the composer. Leave one
blank row above and below each message. Mark the first line with `>`. Align
continuation lines with its text. Replies use `•`, or `*` with Simple symbols,
and align continuation lines with the reply text. Neither needs a separate
speaker title or a `streaming` suffix.

Reasoning uses a label in regular weight indented two columns and a muted body
indented four. Tool headers indent two columns and accent the action. Color the
state while keeping targets and outcomes in ordinary text. Results start with
`  └ `, or `  | ` with Simple symbols, and indent continuation lines four columns.
Auxiliary headers have no speaker bullet.

Separate tools and reasoning with one blank row, reclaiming decoration first on
narrow screens. Name other sources when attribution requires it. Preserve these
roles in records and accessibility output, both during live updates and after
history loading.

Use broad backgrounds to identify selections and local surfaces. Do not assign
each speaker a saturated palette. Syntax and diff colors describe content. Diff
signs and status must remain readable under selection colors. Links retain an
underline or another cue that does not depend on color.

Picker rows share a label, context, and state or unavailability reason. Notices
share a summary, details, and supported recovery. Tool summaries share an
action, target, outcome, and disclosure for long results. Command suggestions
retain unavailable actions and explain why they are unavailable. Reuse these
compositions while preserving the needs of file trees and diffs.

Selection, focus, and activity can coexist. Label loading, empty, failed, and
unavailable states distinctly.

### Symbols and text layout

Unicode is the default. Simple symbols replaces interface decoration and hints
with ASCII. It preserves content, paths, model output, and copied text exactly.
Neither mode requires an icon font or emoji markers:

| meaning | Unicode | Simple symbols |
|---|---|---|
| selected row | `›` | `>` |
| collapsed/expanded | `▸` / `▾` | `[+]` / `[-]` |
| child | indentation, optional `↳` | indentation |
| omission | `…` | `...` |
| separator | `·` | `;` |
| border | rounded corners, single box lines | `+`, `-`, `\|` |
| direction hint | arrows | `Left`, `Right`, `Up`, `Down` |

Selecting text must not open a disclosure, and a completed stream or child
report must not imply verified success. Exclude decoration from copied source.
Measure the terminal width of each symbol set. Changing symbol mode recomputes
layout and pointer targets while preserving source selection, drafts, and
reading position. Align the action, target, and outcome in compact summaries. On
narrow screens, move context to continuation lines.

Abbreviated paths must remain distinguishable, with their full values available
for inspection. Avoid arranging prose in columns or adding boxes and badges that
do not serve an interaction.

Clip and align text in terminal cells without splitting graphemes. Reserve space
for omission markers before clipping, including in labels and headings. Wrap
prose at language boundaries and respect CJK punctuation where possible.
Otherwise break at grapheme boundaries. Copies preserve original whitespace and
punctuation. Code, diffs, and paths follow literal reading rules rather than
prose reflow.

### Appearance and accessibility

Appearance defaults to Auto. High contrast dark and High contrast light pair
foreground and background colors for every surface, selection, and focused
control. An explicit appearance overrides theme changes until the user returns
to Auto. Changing appearance preserves layout, drafts, focus, and source
selection. It changes neither the global terminal theme nor the Session binding.

Color also defaults to Auto. Off uses terminal-default foreground and background
without application RGB or indexed colors. It retains labels, bold, underline,
reverse selection, mouse interaction, and the cursor. Color Off temporarily
overrides the selected appearance, labels it inactive, and retains it for later
use. Symbols remain an independent preference. All these preferences follow the
Settings rules for preview, Apply, and persistence.

When the background is unknown, Auto keeps terminal-default text and surfaces.
It uses named ANSI cyan for accents, yellow for attention, and red for errors.
It also uses cues that do not depend on color. Do not assume a dark background.
A reported color does not describe transparency or background images, and
painting cells may leave the terminal transparent. Offer explicit appearances
and terminal adjustments without promising contrast on an unknown background.

Choose colors for the effective output depth. Check contrast after reducing
colors to that depth on ordinary text, code, diffs, and selections. True-color
roles need not satisfy unused 16-color mappings. Because users can customize
indexed colors, xterm defaults provide a baseline rather than measured contrast.
Target the [WCAG text
contrast](https://www.w3.org/WAI/WCAG22/Understanding/contrast-minimum.html)
ratio of 4.5:1, including supporting text, notices, and selections.

Bold text in a terminal does not count as a larger font. Necessary control and
focus indicators target 3:1 against adjacent colors. A decorative border can use
a lower ratio if another cue conveys the same information. Unknown colors
provide no numeric contrast guarantee, and Simple symbols provides no guarantee
about fonts or glyph widths.

Keep focus visible through overlays and resize. Finding and operating a control
must not depend solely on color, hover, motion, or a particular font. Users must
be able to disable motion without losing information.

Keyboard access and access for people with low vision are baseline requirements.
Screen-reader support needs separate qualification for each named operating
system, terminal, and assistive technology combination. Verify that users can
identify the active Session, focused control, and its value. Also verify
selection state, expansion state, errors, and available actions. Verify coherent
reading order, discoverable status without moving focus, and deliberate reading
without reannouncing the entire stream.

Users must be able to revisit status and read or copy retained output. A cell
grid alone provides no widget semantics. Record unsupported workflows and
qualified alternatives in [Status](status.md). JSONL access and keyboard-only
tests do not establish accessible interaction.

### Status and recovery feedback

| fact | location and meaning |
|---|---|
| application failure | Show it in the status row. Distinguish saved observations from interrupted execution. |
| delivery | Show admission state beside the message or recovered draft: pending, rejected, or unknown. Admission is separate from execution. |
| execution | Show recorded progress, waiting, interruption, and outcomes in activity and status views. |
| attention | Identify the target and reason. Make diagnostics and supported recovery reachable from the work view or Status. |

Update routine progress in place. When progress cannot be measured, show the
reported phase or an indeterminate label. Do not derive a percentage from
elapsed time or prose. Keep failures beside their source while preserving the
query, choices, draft, and references. Prior results retain their original query
and a stale label. If a global announcement repeats a condition, it retains that condition's identity and resolution state.

Unresolved failures and required actions take precedence over routine progress
and success. Within that priority, show blockers of the current action first.
Then show other conditions in the selected Session. Show conditions in other
Sessions last.

Keep announcements with equal priority stable until a condition is resolved,
hidden, or its context changes. Identify conditions by operation and target.
Repeated reports update one condition, and late results cannot clear a newer
failure. Retain unresolved conditions with the state that owns them rather than
in a notification history. Routine success needs no retained notice.

Status and Warnings inspect conditions without adding messages, acknowledging
them, or resolving them. `Hide notice` suppresses announcements until the
required action or severity changes, while keeping details reachable. Preserve
the selected condition and reading anchor. Offer full, copyable diagnostics and
only recovery actions supported for that target. An admission retry preserves
the request identity. An output-read retry never reruns a tool.

When offline, make Reconnect reachable and explain why Retry admission is unavailable.
Reconnect refreshes facts without replaying actions. After readiness, an
explicit admission retry submits the same identity. Every action produces
pending feedback or a refusal reason, even if its prerequisite changed after the
frame was drawn.

### Status details

Status is a read-only, selectable work-area reader for the selected Session or
local draft. Group its content in this order:

| group | content and relevant destinations |
|---|---|
| identity and execution | title, full Session ID, parent, full working directory, and execution state; Open parent and Inspect failure |
| work and attention | execution state, running operation count, known blocked operations and waiting reasons; Open source or Inspect operation |
| model and context | effective Session model and reasoning override, estimated context tokens and window; Model and Compact context |
| usage and budget | reported charged tokens and remaining balance, with the budget owner and scope; Budget |
| goal | recorded objective, state, and reason, or No goal; Goal |
| authority | a concise binding summary; Tools and access |

Use Session snapshots for effective Session values. Use saved and effective
settings for backend defaults. Use operation records for activity.

A local draft shows its candidate model/directory as unsent choices and has no
fabricated usage or Session identity. Missing data is unavailable, not zero.
Estimated context is an estimate, and charged tokens include retained
reservations.

Neither is a monetary bill. Explain root-shared budgeting under [Goal and
budget](#goal-and-budget). Do not infer offered model tools from the binding's
tool list. Authorization and discovery for each request are different facts.

Status updates facts in place while preserving source selection and reading
position when that source is unchanged. Disconnection labels execution and usage
as last known. Copy full status reads the same current projection with its
freshness labels.

Opening a linked view retains Status as the return target. Loading a missing
source reports pending state or failure locally. Other groups remain usable.
Opening Status performs no model or provider request.

### Waiting and immediate feedback

Editing, focus, and selection respond locally. An accepted asynchronous action
shows pending state on the next frame. A refusal shows its reason. Neither
proves backend admission. Identify the target within the existing component. If
a result arrives before that frame, show it directly without forcing a loading
flash or minimum wait.

During longer waits, retain the reported phase or reason and supported return
and cancellation actions. Text must remain understandable without animation.
Elapsed time and unrelated output do not establish progress or a stall. Leaving
a view does not cancel backend work. Cancellation names its scope and follows
the existing request correlation and deadlines, without introducing a UI retry
policy.

Keep compact recorded activity reachable while reading older output. A duration
observed by the client is neither authoritative nor a footer counter.

### Content provenance and completeness

Readers and expanded results identify source and completeness beside the heading
or affected range. Distinguish what can still be obtained:

| condition | presentation and next action |
|---|---|
| folded or shortened presentation | indicate hidden content and offer disclosure; the retained source is unchanged |
| paged or unloaded content | identify the loaded range and offer another read when available |
| capture or retention truncation | state that the original output was not fully retained; expanding cannot restore discarded bytes |
| unavailable retained content | explain the failed or unavailable read; never substitute the current file |
| current workspace content | name the file and returned version when available; Refresh performs a new read |
| captured reference or retained output | identify the retained source; inspection does not refresh or recapture it |
| stale query result | identify its original query and pending/failed refresh; it is not a result of the new query |

Counts and limits must come from data or local measurement. An absent total is
unknown. An ellipsis alone cannot distinguish these conditions. Copy actions
name their scope when ambiguous: selection, loaded excerpt, or retained output.

A failed full-content copy reports failure instead of copying a partial
substitute. Selected explanatory text can be copied, but generated summaries and
labels are never presented as original record content. Decorations are excluded
under [Selection and copying](#selection-and-copying). [Workspace and
review](#workspace-and-review) owns capture semantics.

### Pickers and actions

Use browsers to find objects, readers for sustained reading, forms to edit
values, and anchored menus for short choices. Requiring Enter to accept a choice
does not by itself justify blocking the rest of the interface.

Commands starting with `/` appear above the composer without moving it or the
history. The editor retains the slash, query, and focus. Show at most eight
candidates, reducing that number to fit, and include each action's purpose or
unavailability reason. Use one list without a second query or preview pane. Each
action appears once. `/clear` explains that work and history are retained,
Reconnect appears only offline, and mode switches omit the current mode.

Up and Down select a suggestion. Tab completes it without executing it. Enter or
a click runs it.

Esc suppresses suggestions until the command token changes. Unrelated edits and
output do not reopen them. Execution removes only the prefix through the cursor
and preserves the suffix. Bracketed paste stays literal, and unknown commands fail locally
rather than becoming model input.

Browsers name their scope, use the available height, and show effective
navigation and return actions. Use spare width for distinguishing columns or an
optional preview rather than a fixed centered box. Compact menus anchor near
their origin or the composer, stay within the screen, and limit their visible
scrollable rows. That limit does not determine browser height. Use readers for
long diagnostics, help, and history.

Highlighting a file never captures it. Objects have stable identities, so
refresh preserves selection or chooses a visible fallback without activating it.
Distinguish similar names by path or scope. If essential choice text is clipped,
offer scrollable details with a return action rather than accepting the choice
automatically. Keyboard and pointer paths expose equivalent information and
actions.

Keep one transient menu. Opening another choice, reader, or form replaces it.
Only the active interaction receives keys, except for completion owned by the
editor.

Esc and Ctrl+C dismiss the menu without applying a change or interrupting
execution. A click outside dismisses it and is consumed. Enter or Save in an
inline editor targets that object. Settings still requires Apply.

Each destination retains its originating view and control, query, selection,
details, and reading anchor. Nested choices return to their field. `Back to conversation` is separate from returning to a browser. Later navigation
supersedes the retained origin, and stale replies cannot reopen it.

If the origin disappears, preserve the surviving draft and query. Explain which
object is unavailable. Resolve focus within the original region. Use the
composer only if no suitable target survives there. These are retained view
states, not another history mode.

Ordinary navigation, selection, and exit need no confirmation. Consequential
actions explain their target, scope, and effect in the owning view before
explicit acceptance. Use a blocking dialog only when inline controls or readers
cannot meet the need. [Authority](#attention-and-decisions) defines confirmation
of an actual action.

### Fullscreen context and feedback

A browser that covers the normal footer retains compact Session and workspace
identity, connection problems, attention, and a labelled route to Sessions. It
uses the shared [priorities](#status-and-recovery-feedback). Updates cannot
reorder rows or replace the query, focus, or navigation. Condition inspection is
reachable by keyboard and retains the browser as its return target. Passive
status is not a Tab stop.

Shorten secondary metadata before removing the target, problem, or control. If
required content still does not fit, show the resize notice. Local commands keep
the screen under the client's control and preserve the current context and
conditions under the same rules.

### Available space

Measure terminal cells: columns determine text width, rows determine how much
content fits. Do not infer usability from pixel orientation or a width-only
breakpoint. Allocate the actual footer rows, composer, and any reference or
Shell controls before laying out the work area. Global notice and hint space
share the supporting row defined in [Screen](#screen). Do not reserve a second
notice strip. In short windows, attachments use one-line summaries with details
on demand.

On narrow terminals, shorten names and paths. Hide optional status fields before
removing the current target, execution problems, or attention marker. Keep full
values reachable through Status.

Directory overflow does not displace the supporting row's current action hints.
On short terminals, omit routine hints and decorative spacing before reducing
reading space. Preserve an actionable blocker and the minimum usable editor.
If these cannot fit alongside one work row, use the resize notice.
Keep interruption available while the resize notice is visible.

The composer grows from one to six text rows and then scrolls. In short
terminals, it stops growing earlier to leave at least four work-area rows.
Remove decorative padding before reducing the editor to less than one text row.
Its `>` prompt (`!` in Shell mode) stays visible and clickable.

Focus-only changes update emphasis and hints within allocated rows, without
resizing the composer or footer. Streaming counters and changing hint lengths do
not trigger line wrapping or alternating heights. Recompute rows when notices
change, modes change, or the terminal resizes. Preserve the reading anchor and
draft cursor. Shell target and sharing controls remain beside their composer.
Footer compression must not hide them.

An open reader shares the remaining work area with the conversation. Apply these
initial sizing rules to content space, excluding headings and controls:

| available content space | arrangement |
|---|---|
| at least 109 columns and 10 rows | Show conversation on the left and the reader on the right. Allocate roughly 40% to conversation, bounded to 48–84 columns. Keep at least 60 reader columns and one separator. |
| too narrow for that, with at least 21 rows | Show conversation above the reader. Allocate roughly 40% to conversation. Keep at least eight conversation rows, twelve reader rows, and one separator. |
| neither fits | Show one reading region at full width. Opening a file selects the reader. Resizing preserves the active region as described below. |

These dimensions are starting layout values to verify in terminals, not claims
about an industry standard. Long source lines and diffs remain horizontally
scrollable. The primary reading area receives spare space. There is no arbitrary
tiling, draggable pane tree, or permanent multi-Session grid.

Resize preserves the selected object and focused editor or reader. If a split
collapses, show the region containing focus. If the composer has focus, keep the
last active reading region. Workspace reveals the reader when hidden. `Back to conversation` closes it, retaining the inspected item for reopening. Expanding
restores an open reader alongside the conversation without stealing focus.

Text selection stays tied to its text-region offsets, never screen coordinates.
If even the compact view cannot show its active control, show a resize notice
without discarding state or disabling interruption.

### Reading and updates

Streamed replies grow and confirm in place under the [stream
lifecycle](client.md#outbound-objects), without duplicate entries or separate
preview boxes. Interruption does not imply success. Keep tool activity and
results together under [Conversation details](#conversation-details). Commentary
stays visible, and final replies link artifacts with relevant checks and
unresolved work.

Opening a saved Session loads its latest history. Follow new output
only when the reader is at the bottom and has no text selection. Browsing older
output preserves the source anchor and shows that new content is available.
Place a centered, accented, bold `Jump to latest` action in a stable navigation
row rather than in transcript entries. With Color Off, retain the label, bold,
and shared focus cues.

Explicitly returning to latest or moving to the bottom resumes following.
Expanding an entry keeps its screen row where possible. Resize and streaming
clamp the viewport to the anchored content rather than jumping to the newest
output.

Fullscreen search is scoped to the current Session. Results name the message or
operation and show surrounding text. Opening a result reveals its place, expands the
relevant detail, and highlights the source. Return restores the query, reading
anchor, and folds without changing the draft. Search includes retained reasoning
and tool details beyond collapsed labels.

Label unavailable content and matches that need another read. Distinguish
exhausting the results from a failed search. Scan local text in bounded batches
so typing and cancellation remain usable. Backend searches use paged queries.

### Attention and decisions

Show model questions as conversation content. Users answer through the ordinary
editor. Reading a question never replaces the draft or starts a separate input
mode. Returning later restores the Session's draft and reading position. The
interface can navigate to the recorded waiting reason or relevant message.

Do not parse prose into required fields or count unanswered questions. Do not
claim that the model accepted an answer. Sending an answer follows ordinary
message admission and execution feedback.

Distinguish work that is explicitly waiting for user input from work that is
still running with a notice to inspect. Use recorded state and reasons. An idle
Session or a question mark in model text does not establish a pending decision.

Keep supported unresolved attention visible in Sessions and at its source.
Background attention never opens a modal, changes the selected Session, or takes
editing focus. A Runtime update updates the same recorded condition.
Obsolete actions become unavailable without erasing this client's draft.

The attention action opens the existing Sessions overview with an explicit Needs
attention filter. Preserve the previous query, filters, and selected identity
for Back. A highlighted Session shows its recorded reason and an Open reason
action. A known operation opens operation details. A goal wait opens Goal.

A retained message opens its source in the conversation. If the source cannot be
resolved, show the known reason and Open conversation. Never guess a message or
declare the condition resolved. For several conditions, let the user choose a
labelled source. Inspecting a child names that child and its parent. Mutation
controls never silently target the parent.

Confirmation follows [tool authority](tool-interface.md#authority).
A reviewed tool waits within its invocation when backend configuration requires user approval.
The Question panel submits an action-specific answer; Runtime validates it before continuing that action.
Other questions return sourced answers to the model.
When requesting confirmation, make the proposed action, target, and requested scope readable. Show long commands or
evidence in the existing detail reader. Provide a return to the same source.

A short affirmative reply is not a general permission grant. Adapters still
check confirmation against the exact request. Model wording cannot create
authority or an interactive approval control.

Make backend-supported recovery reachable from the work view, Status, or the action menu.
Name the target and effect, such as retrying a read or inspecting an unknown operation. Closing details,
hiding a notice, declining a proposed action in a reply, and stopping work are
different operations. Esc returns from these views without submitting a refusal, clearing a waiting state, or cancelling execution. Do not offer
Skip or Resolve unless the corresponding operation has a defined backend effect.

For an unknown outcome, show the operation's arguments, observations, and available inspection handle.
Let the user provide attributed evidence or explicitly request another action.
Explain whether that action can repeat external effects.
Do not offer a generic Return result control that turns a user assertion into a confirmed tool return.
A Runtime update can remove obsolete actions without erasing an unsubmitted draft.

## Conversation details

Keep bookkeeping outside the main reading path. Use the existing detail
interactions rather than adding another page, command, or verbosity mode:

| content | default | explicit inspection |
|---|---|---|
| messages and replies | readable prose with shared speaker treatment | retained source and provenance |
| tool activity | action, target, outcome, result up to 20 rendered rows | remaining result, then diagnostics |
| provider reasoning summary | labelled supplied text up to 20 rendered rows | remaining supplied summary |
| references and attachments | readable preview or meaningful name | retained content, technical diagnostics |
| failures and required actions | reason beside work even when folded | full error, supported recovery |

Build summaries from recorded ranges, change counts, test results, and excerpts.
Do not make a model call to summarize the display. Label running, waiting,
interrupted, and unknown states explicitly. A successful process does not prove
task success. Show each fact at the level where it is useful. Ordinary success
needs no banner.

A host command uses one `Run on host` entry throughout review and execution.
Structured backend state supplies reviewing, awaiting approval, approved, denied, review failed, and review cancelled labels.
The body shows the command, backend directory, account access scope, request reason, and recorded decision reason.
Historical resource requests retain their original scope display.
Host input uses an `Interact` entry with its own approval and exact input; it retains the original process scope.
Command and reviewer text remain literal.
Internal reviewer responses remain inspectable records and do not appear as separate assistant replies when history reloads.
The same entry shows the process result separately; approval never implies successful execution.
Retained metadata supplies the decision after reconnect without another request lookup.
Other reviewed tools use the same approval labels and retained decision reasons.
Manual task-grant questions show the full boundary and `Approve for task`; single-action questions show `Approve once`.
The [tool authorization contract](tool-interface.md#tool-authorization) defines scope, validity, and execution checks.

The 20-row limit counts wrapped body rows and excludes the header and disclosure
control. Short results need no disclosure. Longer bodies show the first 20 rows
and a clickable notice that counts hidden, already loaded rows. That notice must
not promise text that has not been loaded or retained. Expansion shows the
remaining text, and collapsing returns to the preview.

Long content can use the reader. Reasoning is visible by default. Streaming
preserves expansion, and crossing the limit never hides the preview already
shown. Commentary stays separate. Short supplied excerpts may update activity
without duplicating notices or hiding errors and requests for input. Retention
follows [visible reasoning](providers.md#visible-reasoning), independently of
the display limit.

Details inspects the source and labels it as retained Markdown or literal
output. Technical diagnostics show arguments, submissions, metadata, and structured
records separately. Never reconstruct source from rendered cells or summaries.
Generic tools may show excerpts or formatted data with an accurate description
of their scope. Command output stays literal and cannot become Markdown or
interface instructions. [User shell commands](#user-shell-commands) defines its
own preview and sharing rules.

Display structured parts in their source order, once for each actual part. Full
text replaces that part's preview without merging distinct parts that happen to
contain equal text. A small reference needs no technical heading. If an excerpt
or attachment needs another read, offer `View full content`. Use its known name
or `Text attachment`.

Do not invent a filename. Bound reads under the paging and completeness rules.

Unless technical metadata explains a failure or limit, keep it in diagnostics.
This metadata includes part indexes, MIME types, encodings, byte counts, digests, and storage IDs.
Do not generate a
part inventory in the conversation or its first expansion. Preserve literal
words that resemble metadata. For non-text parts, identify the attachment or
unsupported preview accurately rather than decoding it as misleading text.

Successful file reads show the path and literal content without a routine
byte-range summary or `Text:` heading. Label empty, partial, truncated, and
unavailable results, as well as retention failures. Exact ranges remain in
Diagnostics. Omit a redundant reference prompt only if two conditions hold. The
displayed text must cover the returned range.
The reference must identify that same content.

This does not establish that the
entire file was read. Keep actions for distinct, truncated, or unavailable
attachments.

Conversation display comes from records and deltas. [Model
requests](memory.md#request) are composed independently from instructions,
declarations, and selected history. Inspection, folding, older reads, and
appearance changes do not change request context. Stored content, a loaded
excerpt, an admitted Input, and inclusion in a particular request are separate
facts. Compacted messages may remain readable in the client.
A model request may include only a reference or preview of content that the client displays in full.

An item's source label is neither `Model context` nor proof of delivery. Verify
an exact request through recorded artifacts where available, rather than
reconstructing it from the screen. This interaction introduces no request viewer
or context controls.

A click or focused Enter toggles a labelled disclosure through its own pointer
target. Selecting a summary or result never toggles it, and folded summaries
remain selectable. On-demand history loading labels loading, failure, and unavailability
without rerunning work.

Keep outcomes visible and source order stable during parallel completion. Bind
disclosure to its operation through updates, resize, and paging. Readers preserve
copy scope and return origin. Consecutive reads and searches remain separate in
source order. Multiple submissions cannot be presented as one successful execution.
Copying plain text, Markdown, or a raw preview preserves the named scope and
completeness.

## Input and Session controls

The Question panel presents the oldest unanswered question in the selected Session.
It also lists this client's unconfirmed answers, independently of the current question.
When the composer is empty and no other panel is open, a new question opens automatically.
Otherwise, use the `Answer question` button or the action menu.
Existing message drafts remain separate from answer drafts.

Use Up and Down to select an offered answer.
Press Enter to submit the selected answer.
The reader shows the full question and numbered choices with wrapping.
Use Tab to focus the reader, then use PageUp and PageDown to read long content.
Use Tab to reach `Your answer`, enter free text, and press Enter to submit it.
Use Escape to return without answering.
Configured panel navigation and accept bindings replace these default keys.
Selection and focus alone never submit an answer.

Pending answers remain associated with their original Session and question.
After disconnection, reconnect and explicitly retry an unconfirmed answer.
The `Answer question` entry remains available after closing the panel, even when the shared question has resolved.
Retry sends the original answer; editing another draft does not change that request.
Resolved questions disable new submissions and preserve unsent answer text.
Snapshots restore pending questions after reconnect or restart; client drafts remain local to the client lifetime.

Each Session keeps its own draft: text and unsent references, editable while
output streams. Attachments show their names and can be removed before sending.
Bracketed paste inserts literal text without submitting or activating input shortcuts.
Keep pasted text editable and complete within the input limit.
Enable bracketed paste where available.

Treat the draft as one recoverable editing value. Its text, cursor, selection,
undo history, and reference identities belong to the originating conversation
and input mode. That conversation is either an existing Session or an identified
local draft before its first admission. Bind the local conversation to the
admitted Session without losing its editor or pending-operation ownership.
Completion menus and history browsing project that draft. They do not own
replacement copies of its contents.

Returning from a menu or inspection restores the same editor. Submission
snapshots the payload and reference versions before clearing the matching draft.
Admission recovery must preserve newer typing and remain in that originating
conversation, even if the user has switched views.

Retain the submitted editor snapshot, including cursor, selection, and undo
history, until admission is resolved. If its cleared editor is still untouched,
restore that snapshot on rejection or uncertain admission. If the user has
edited since submission, leave that editor unchanged.

Show the recovered message separately with explicit Restore and Copy actions.
Restore swaps in the recovered editor and references.
It retains the complete newer editor for an explicit Return to newer draft action. Returning
preserves edits made to the recovered message for later restoration. Finish that
return before restoring a different recovery in the same conversation.

Do not prepend failed text asynchronously and move the current cursor. Keep
references and request identity with their own recovered message, and never
restore the same request twice. Recovery state is client-local unless explicitly
persisted. It does not promise survival after process exit.

Undo records retain the affected text ranges rather than duplicating unchanged
draft contents at every edit. Consecutive typing remains one undo step, and
undoing that step rebuilds the text once. Cursor-only changes reuse grapheme
boundaries for the same text revision. Editor layout can reuse immutable
geometry for the current text and width. Public mutable arrays must not expose
cached storage. Unwrapped lines use their column index to draw only visible
graphemes and resolve pointer positions.

Keep one full-width editor above the compact footer, using the [available-space
rules](#available-space). Its height depends on the draft and terminal size, not
tool activity, suggestion count, or connection progress. References remain
visibly separate from literal text and expose preview and removal actions. Show
the effective send or completion action in the existing hint location.

If an empty composer has recallable input, show its history key where space
permits. Include its Session scope. A running agent does not disable editing or
change the editor into a different submission mode.

Bracketed paste is one literal, undoable insertion, including newlines and text starting
with `/`, `!`, or `@`. If an input limit rejects it, retain the previous draft
and explain that nothing was inserted.
Copying, editing, undo, and submission use the original text.

A bracketed paste event supplies this distinction reliably.
Ordinary key events do not establish whether text was typed or pasted. Do not
claim paste protection for terminals that omit bracketed paste markers.

Before submitting, check the complete draft against the message-text byte limit.
An oversized draft stays editable, with its references and undo history intact.
Explain that the user can shorten the text or attach it as a file reference. Do
not reject a paste merely because it creates a draft too large to submit yet.

Input shortcuts have distinct purposes. At the start, `/` opens the [command
list](#keys-and-commands). At the start, `!` enters [Shell
mode](#user-shell-commands). In a message, `@` adds a file reference. `#`
remains ordinary text, including Markdown headings and issue numbers.

In message mode, typing `@` at the start of input or after whitespace opens file completion.
Inline and fenced code do not trigger completion.

Search permitted workspace
paths for the selected Session or draft directory. Display relative paths to
distinguish same-named files. Candidates are file names, not uploaded contents.
Completion neither reads entire directories into context nor calls a model.
Arrow keys select a file.

Enter replaces the query with a reference that users can preview or remove. This
uses Workspace's [Add to message](#workspace-and-review) operation. Capture must
succeed before the reference becomes ready to send. That Enter does not send the
message. Esc dismisses completion and keeps the literal text without immediately
reopening it.

Dismissal belongs to that token occurrence: offset-only edits preserve it, while
a different occurrence may open its own completion. A reply must match the
current conversation, draft directory, query, and token before replacing
suggestions. Acceptance changes only that token and preserves following text,
cursor boundaries, and references. An unselected `@path` stays text. Emails,
code, pasted text, and Shell input do not automatically become references. This
shortcut selects files, not agents or tools.

Enter submits the message whether the agent is idle or working. Users need no
separate queue or steering mode. Show their message immediately with a pending
indicator. Remove that indicator after admission without a permanent delivery
label.

New messages guide a later model request, without changing or interrupting one
already in flight. A receipt or running state does not prove that a message was
processed. Rejection preserves the draft and references for editing. Uncertain
admission follows the [restart rules](client.md#startup-and-shutdown).

Resolve each key against one interaction owner. Check the topmost picker first,
then the focused editor's active completion. Check editing and submit actions
last.

An Enter that accepts a candidate is consumed even if the accepted result closes
the menu. Tab completes a command or traverses focus according to the [key
contract](#keys-and-commands). It never queues or sends a message. Empty input
does not acquire a second meaning such as jumping the conversation to its end.
While initialization has failed or shutdown is pending, preserve edits and explain why submission is unavailable.
Opening saved state never submits a draft automatically.

While a request is running, the message hint explains that new input is for a
later model request. It does not offer an unsupported steer or queue mode.
Submitting from a deliberately scrolled reading position preserves that position
and uses the existing new-content indicator. The explicit Jump to latest action
resumes following. Copying, dismissing a menu, or receiving an admission receipt
does not implicitly jump there.

| action | meaning |
|---|---|
| Pause | stop starting new work; running operations may still finish |
| Resume | continue when the pause and resource conditions permit |
| Stop | send `cancel` to the selected Session; report remaining operations, without implying rollback |
| Close attached client | disconnect this client, restore its terminal, and clean up its local user commands; keep host execution running |
| Exit standalone / Quit agent | stop the owning or connected Runtime and all its Sessions, save state, and clean up owned resources |

Session controls affect selected work; Quit agent affects every Session on the connected host.
Standalone exit and Quit agent stop new dispatch and enter bounded cleanup without waiting for Goal completion.
Save unfinished Goals for explicit resume on a later launch.
Report unknown effects or save failures without pretending that all external actions stopped.
Normal exit needs no extra confirmation solely because work is running.

Do not promise that unsent drafts survive process exit unless they were durably
saved. Continuing admitted work and retaining unsent local text are separate
guarantees. Ordinary messages do not require setting a goal.

## User shell commands

Typing `!` at the start of the composer selects `Shell` mode. Enter runs a
noninteractive local command. Its standard input reaches EOF immediately. The
child has no pseudoterminal or controlling console, and the client stays usable
while it runs. Do not classify commands by name, add a terminal handoff, or
rerun a command as an interactive fallback. Show the execution host, directory,
and sharing choice, for example `Shell · local · ~/project · Share with agent`.

The mode remains active after a command finishes or is interrupted.
Esc dismisses active interactions first, then interrupts a running local command.
When the local command is idle, Esc returns to message mode.
Preserve both modes' drafts. Backspace in an empty Shell composer also returns
to message mode. With text present, it keeps its normal editing behavior.

Show a `Message` button beside the sharing choice.
Show the configured dismissal key beside it only when no local command is running.
Activating it returns focus to the message composer without sending or
discarding either draft. Users can send literal text beginning with `!` in
message mode. Bracketed paste never executes a command. Each Session keeps its own mode
and current command.

The TUI runs the user's shell locally under the user's OS account.
If the selected Session's working directory exists on that machine, the TUI uses it. This is a
client effect, separate from the agent's [Docker Sandbox tool](shell.md). It
uses the user's host environment independently of the agent's selected tools. The
directory must exist locally and must not belong to a sandbox or remote host.
Otherwise, request a local directory.

Do not substitute a same-named local path or introduce a remote execution
target. Each invocation starts in the displayed directory. `cd` affects that
invocation, not the Session binding. No backend message or model output can
launch a command on the client.

Present each invocation as one `User shell` entry with the command, running
state or outcome, and a compact output preview. Failure, interruption, unknown
outcome, and unsuccessful sharing stay visible without expanding. A successful
command with no output needs only its heading. Do not add an empty output block
or routine Command/Directory/Host/Capture/Outcome preamble.

The default preview body uses at most six screen rows after wrapping, including channel and omission labels.
It can shrink with available space. While running,
show recent retained output. At completion, show the whole short result or a
head/tail excerpt. Keep stdout and stderr distinguishable without implying a
total order between them. Use known hidden-line counts, or `More output` when a
count is unavailable.

A separate labelled disclosure is reachable by pointer and keyboard under the
[detail rules](#conversation-details). It exposes the retained output and
metadata. Long output can use the existing reader. Expand, copy, and return
never rerun the command or move the conversation to latest. Stable entry
identity preserves the user's disclosure and reading state as live output
becomes the final result.

Capture, preview, and sharing are separate. The six-row display budget does not
truncate retained or shared content. A capture limit is labelled explicitly.
`Show details` promises retained output, not recovery of discarded bytes.
Command, directory, execution host, exit status, and capture diagnostics remain
inspectable even when omitted from the compact view.

Ctrl+C in Shell mode cancels the owned command according to the [key
rules](#keys-and-commands). Optional controls use the same action handlers.
Capture the target and sharing choice at launch so switching Sessions cannot
redirect the result. The client owns these processes.

Stopping an agent does not stop a user command. On normal client exit, terminate
owned commands and report any unconfirmed termination. They do not inherit the
backend's durable shell recovery. Never rerun a command because recording or
delivery failed.

Command completion includes owned descendant cleanup, even when a descendant creates a new operating system session.
After successful cleanup, report the command's exit code.
An incomplete cleanup remains visible; command exit alone does not establish it.
See [Process and network boundary](sandbox.md#host-side-adapters) for operating requirements.

Read standard output and error through separate pipes. Sanitize each stream
before showing or sharing it. Remove terminal styling, queries, and control
bytes. Apply carriage return, backspace, and erase-line to the current progress
line. Omit alternate-screen content and label the omission.

Mark non-linear screen rewrites as partial rather than fabricating a transcript.
When Unicode progress text cannot be mapped reliably to terminal columns, omit
the ambiguous capture and mark it partial. Keep at most 131,072 UTF-8 bytes per
stream (262,144 total) for the result and optional sharing. Continue draining
after that limit. Mark truncation explicitly.

The live preview updates at most ten times per second and once on completion. If
output remains open two seconds after the command exits, stop waiting and mark
the result incomplete. No raw terminal controls enter the UI or model context.

`Share with agent` is the default. On completion or interruption, submit the
observed execution as one [context-only message](memory.md#request),
using normal admission, content retention, and deduplication. Store the command,
execution host, directory, outcome, and any captured output. The complete
message text, including its descriptive prefix, must fit the 65,536-byte UTF-8
limit. If it exceeds that limit, keep the result local and mark sharing as refused.
The user can copy an excerpt into a later message.

Do not silently truncate the shared record to fit the message limit. Mark
capture or retention limits explicitly. The record enters history after
acceptance and the next model request after that.

It neither starts a request nor modifies one already running. Until acceptance,
show it as unshared. An explicit delivery retry reuses its identity and payload
without executing again. A new conversation can be created by this first
context-only message with the chosen binding and without a model call.

`Local only` keeps the command and output in the client's temporary view,
outside backend history, model context, and application logs. It is selected
before execution. Changing a later command's choice does not retract already
shared content. Users may explicitly attach selected output to a later message.
This choice controls sharing of the command record, not visibility of files or
other effects the command creates.

## Sessions

List Sessions by name, directory, activity, state, and parent. Finishing a reply
does not close a root Session. It remains available for further input. A child report
does not prove success. Goal outcomes show the recorded model decision and its stated observations.

Open the fullscreen Session overview with `/sessions`, the visible Sessions
action, or Sessions from `/`. It uses the available terminal width and height.
The compact-menu size limit does not apply. Place search and directory/state
filters above the list and effective keys below it. On wide screens, an optional
detail region describes the selected Session. Remove that region before reducing
the list to an unusable width.

On short screens reduce secondary filter labels and metadata before list space.
Full values remain inspectable.

Help users recognize a Session before opening it. Show its title, workspace,
recorded activity, and recency. Optional details show full identity, parent,
model, and waiting reason. Where available, include a labelled retained
conversation excerpt. Keep missing information explicitly unavailable instead of
filling it from another Session or generating a model summary.

Use the excerpt already included in the Session snapshot or query row. Flatten
whitespace and bound the visible excerpt. Omit secondary details on a short
screen before reducing the list below four rows when those rows fit. A preview
failure leaves the selected row and its Open action usable when the conversation
is still accessible. Search has distinct loading, no matches, and failed states.

Choosing a Session opens its conversation. Returning without a choice restores
the prior view, draft, focus, and reading position without switching the current
Session. Reopening the overview retains its query, filters, selected identity,
and scroll while refreshing data.

Highlighting a different Session previews it without retargeting the composer or
execution controls outside the overview. With the list focused, Up/Down selects
a row and Enter or Right opens it. Search and filter fields retain their editing
keys. Esc or Ctrl+C first closes an open menu or inline rename editor.

Otherwise, it returns to the originating view without cancelling execution. This
also applies in a search field. A click selects a row. Its labelled Open action
enters it.

The empty, focused composer may expose `Left: Sessions` beside its existing
hints. This shortcut requires no draft text, unsent reference, completion,
selection, or paste in progress. The effective Left binding must still mean
cursor-left. Otherwise Left keeps its editing or local navigation meaning. The
visible Sessions action remains available without remembering this shortcut.

Use one overview for current and retained Sessions. Default rows summarize
roots. Show child activity and unresolved attention in their parent's summary.
An explicit disclosure or selected-Session action reveals delegated work without
flooding the default list. Search can reveal a matching child with its parent
identified.

The same child remains directly inspectable and addressable. Session rows use
list navigation, not file-tree key semantics: Right opens the highlighted
Session even when it has children. Reveal children through the labelled
disclosure action, activated by click or Enter when that control has focus.
Showing children never changes what Right does on a Session row. On entry or an
explicit sort/refresh, prioritize Sessions needing attention, then running and
recently used Sessions.

Update status in place while the user is browsing. Background changes must not
move rows under a pointer or repeatedly shift the selected row. Keep changed
counts and filters visible without silently activating another Session. Retained
ended Sessions and children remain discoverable through paged history.

When rows refresh, keep selection and pending actions tied to Session identity.
Removing a row must not redirect its actions to another Session. Other Sessions
produce attention notices without switching or mixing into the current
conversation.

Use a short excerpt of the user's first nonblank ordinary message as the Session
name. Collapse whitespace and keep the excerpt after history cleanup. Later
messages do not replace it. A manually set title takes precedence.

In the Session list, an unnamed Session uses `New session`. A child can use its
delegation objective. Naming does not call a model. IDs and selectors remain
stable routing keys.

`/rename` opens an inline editor beside the current Session identity. Rename in
the overview edits its explicitly selected Session. `/rename <title>` saves
directly. Titles must be a nonblank single line of at most 80 Unicode text
elements. Runtime publishes the updated Session to the interface and returns
a `renamed` response with the request `id` and Session ID in `items`. Renaming
adds no conversation Input and does not change model context.

```text
Sessions                           [+ New session] [Search]

Needs attention
  Website update       waiting for an answer    ~/site
Running
  v Fix login          running tests            ~/app
      Inspect restore  running
      Add tests        report returned
Recent
  Update docs          idle                     ~/app

Selected: Fix login / Inspect restore
[Open conversation] [Workspace] [Pause] [Stop]
```

New session opens an empty conversation using the client's invocation directory
and default model. Users can change either before sending, browse directories,
or explicitly create a directory within authorized access. No objective or goal
is required. Until the first message is accepted, the conversation is a local
draft. A shared shell record can be that first message.

Opening a local draft does not create a stored Session or call a model. The
first message creates the root Session with the chosen settings. On rejection,
preserve the draft and settings instead of silently substituting different ones.

Users can open any authorized root or child to inspect retained messages, tool activity, and outcomes.
Headings and action controls name the target; viewing a child never redirects an action to its parent.
Direct user input retains its user source and follows Session input rules.
It does not impersonate a parent message or revise a Goal by itself.

Show whether a child is running, idle, suspended, or closed, separately from pending report delivery.
An idle child can receive an authorized follow-up under the [delegation contract](subagents.md).
Completion alone does not require creating another child.
A closed child remains inspectable; further work requires a new Session.
Parent controls show their descendant scope.
Child reports return to the parent for integration.

## Goal and budget

Goal shows the selected Session's objective, revision, status, reason, and available observation references.
Show No goal when absent, with Set goal for an eligible root.
Display retained sources as links and label unavailable detail.
Completion means that the model reported completion from its available observations.
It does not mean that the harness independently verified the result.

Show execution suspension separately from Goal status.
A waiting Goal explains what input or observed change it needs.
A suspended Session names the limiting resource, interruption, or user control.
Explicit Resume uses current authority and does not replay unknown tool actions.

Show Reactivate goal separately for a completed, failed, or cancelled Goal.
This action checks the reviewed revision and preserves earlier decisions.
It permits a fresh run without bypassing independent pause, restart, or resource blocks.

Keep the recorded objective above Edit goal.
Editing creates a local draft with the complete objective.
Apply sends that objective and the reviewed revision.
Tests and reviews appear as ordinary observations, without a mandatory checklist or verification stage.

If the revision changes during editing, preserve the edit. Ask
the user to review the newer definition before applying. Do not overwrite the
edit automatically. Send the reviewed goal revision as `expected_revision` when applying or clearing a goal.
The backend atomically rejects a stale revision. Preserve the draft after rejection and refresh the current goal before review.

Separate Clear goal from Stop work. Clear stops automatic continuation and
leaves admitted actions alone. Stop follows Session cancellation, including
descendant scope and uncertain effects.

The view describes each effect before its explicit action. An admission receipt
is not a completed cancellation. Child goals can be inspected here. Changing an
assignment uses the explicit `followup.goal_change` contract and its revision check.
The view identifies the parent authority and child target before submission.

Budget shows the root owner, reported charged tokens and balance, and current
limit from the Session snapshot's budget metadata. If that information is
unavailable, label it unavailable and offer inspection. Do not infer the limit
or redirect an edit. Children share the root budget.

Opening Budget from a child names that relationship and offers Open root budget.
It never changes the mutation target implicitly. Null balance means no
configured budget, not zero remaining. Charges include reservations, children,
retries, and compaction under [Budgets and
limits](../ARCHITECTURE.md#budgets-and-limits). Do not reconstruct the limit by
adding charges to a balance that may be clamped at zero. Budget is a token
constraint, not a monetary spending guarantee.

The edit names its input New total token budget, not Additional tokens. Require
a nonnegative integer, explain that the limit can only increase, and let the
backend validate the current limit. Retain the proposed value on refusal or
unknown admission. Show pending separately from the last recorded balance and
update from authoritative state. Raising the budget does not clear another pause
reason or guarantee that work has resumed.

### Pending input recovery

For a context-fit block, show the blocking message and its retained content.
Offer Withdraw only for pending user input under [Input withdrawal](client.md#input-withdrawal).
Preserve the message after success and label it withdrawn.
A shorter replacement is a new message; it does not rewrite the original.
If dispatch wins the race, show the conflict and retain the original message.
After correction, offer explicit Resume and show any remaining suspension reason.

### Conversation rewind and fork

With an empty composer and no running work, press Esc twice to edit a previous prompt.
The first press shows a hint; the second opens the turn picker.
Use Left or Down for older prompts, and Right or Up for newer prompts.
Press Enter to confirm, or Esc to cancel without changing history.
Use Load older turns to browse earlier pages.
The `/rewind` command opens the same picker.
Only initial messages at retained user-turn boundaries appear.

Confirmation reads the complete original input before submitting the rewind.
After acceptance, the composer restores its text and saved attachments.
If a newer draft exists, restoration appends that draft after the original text and keeps its references.
Cancellation, navigation, or draft edits during preparation prevent a late response from submitting the rewind.
Unavailable original content causes refusal without changing history.
Rewind keeps the current Session.

Disconnection preserves an unconfirmed rewind with its original text and attachments.
After reconnecting, reopen the turn picker and confirm the retained prompt to continue the same operation.
The picker preserves that prompt even if refreshed history excludes it.
Reconnection does not automatically resend the rewind.

Use `/fork` to continue from the current context in a new Session.
User-message actions also offer Rewind before this turn and Fork before this turn.
Fork selects the new Session after admission succeeds.
An unconfirmed fork survives disconnection.
Repeat `/fork` to confirm the original operation instead of creating another branch.
Confirming the same Fork before this turn action also preserves its original request identity.
Finish an unconfirmed fork before choosing a different turn.
Both actions preserve external files and resources.
All connected views reload after the selected path changes.
See [Conversation selection](client.md#conversation-selection) for the shared contract.

## Workspace and review

The full Workspace browser is an optional client feature.
The baseline supports path or attachment input, source inspection, and a read-only diff view.
File trees, change filters, and excerpt capture are not prerequisites for Session execution or recovery.
The following browser and capture rules apply when those features are enabled.
Existing implementations retain their source, draft, and conflict protections.

Workspace follows the viewed Session's actual directory.
Files and Changes open two filters of the same fullscreen browser.
The browser keeps its path query, selected row, and expanded directories. Enter
or a row click opens the selected file or diff in one reader. It also closes the
picker. Highlighting a row does not replace an open document.

Choosing another item replaces the reader's content, not the conversation.
Reference inspection uses this reader.

Keep the file picker focused on finding and choosing a file. Its default
controls are a path/name field, the Files/Changes switch, and Options. Enter in
the field searches. There is no separate Find button. Options reveals refresh,
ignored-file visibility, browsing an entered path, and explicit directory
operations. Changes shows the changed-file list, refresh, and the diff
comparison selector, without file-search or directory controls.

Attachment selection omits Session-directory operations. Show only the active
tree, search results, or Git changes. Do not show retained results from another
view in the list.

The reader follows the [available-space rules](#available-space). It stays
closed until requested and preserves the inspected object and reading position
when covered or revisited. `Back to conversation` closes it and restores
conversation focus and reading position, leaving the draft intact. Esc dismisses
a picker or selection first, then closes the reader.

Files and Changes reopen the picker. Tab and Shift+Tab move among visible
controls and reading areas. New output never changes the inspected file. While
the conversation is hidden, its return action indicates unread output.

File links in messages and structured tool results open the named file and
range. Use the shared [provenance and completeness
labels](#content-provenance-and-completeness). Users can select an excerpt, add
it to the message, and give guidance through the existing composer. Opening,
browsing, or highlighting content alone never captures context or sends input.

| operation | behavior |
|---|---|
| browse | expandable file tree, path search, file preview, and line navigation |
| inspect changes | list added, modified, deleted, renamed, untracked, and conflicted files; distinguish staged and unstaged changes |
| read a diff | name both comparison sides; deleted files remain accessible in Changes |
| add context | add a file, message, log selection, or diff excerpt to the composer for review before sending |

Git status uses labels or symbols as well as color. Directories may summarize
descendant changes. Ignored files are hidden by default with an option to show
them.

Non-Git directories still support browsing. Large files have bounded previews
with navigation. Binary files show metadata rather than misleading text. Refresh
preserves selection and expanded directories.

Workspace changes are not attributed to an agent without evidence. Reviewing an
applied change is not permission to execute it. This reader shows existing
content and differences. It does not offer Accept/Reject or checkpoint rollback
without a corresponding backend operation. Execution confirmations remain
attached to their requesting call in the conversation.

Add to message captures the selected bytes and their source: file path and
range, message identity, or both diff bases. Workspace and `@` use this same
operation. The reference becomes ready only after capture succeeds. Reusing a
retained content reference avoids copying its bytes again. If a versioned
preview has changed before capture, ask the user to refresh or keep the
available snapshot. Sending retains that snapshot with the message, never
rereading a path as its replacement.

A failed capture or admission leaves the draft available and does not silently
omit the reference. Refreshing a reference is an explicit action. Closing the
picker leaves an in-flight capture attached to its original unsent draft. Until
capture completes or fails, refuse submission for that draft. Explain the
refusal.

Retain the text and ready references. Other conversations can still submit. A
successful response cannot close a picker opened after the capture began. After
failure, retain the draft and report the failure so the user can retry capture
or explicitly send without it.

Before a Session exists, workspace queries and capture use the draft's explicit
directory under the authenticated user's authority. They create no Session or
model request. First-message admission validates the binding and retains its
references together. Adding a reference grants access to its bytes, not its
directory. Browsing, Git queries, and directory creation are explicit client
operations. They do not require model calls.

File operations enforce the configured host directory boundary, exclusions, and operating-system permissions.
Naming a path grants no additional access.
Editing in the client and Git write operations are outside this iteration.

## Client operation boundary

[Inbound objects](client.md#inbound-objects) owns operations used by
terminal and script interfaces:

| operation | boundary |
|---|---|
| list Sessions | authorized roots/children/retained ended work, parent identity and paging without a known ID |
| read/inspect | explicit Session/operation/submission, retained text/arguments/errors/reasoning and source/availability, source-qualified live events |
| send guidance | new root selector versus existing Session ID; preserve source, reject ended targets |
| share shell | context-only metadata/output, deduplicated without execution or model wake |
| control | explicit Session/operation, scope, admission and subsequent outcome |
| start conversation | local until first message and chosen binding admit atomically; directory creation explicit |
| workspace/capture | authorized query/comparison and versioned selected bytes, not formatted output or a path reread |
| configure | Session bindings versus defaults, refusal/restart needs |
| capabilities | existing authorized Session's binding/catalog/availability without execution |

Target forms are mutually exclusive: selectors may create root Sessions. Session
IDs address existing work. Never reinterpret a child ID as a root selector or
redirect a missing or unauthorized target. Admit the first message and its
binding together, rather than sending the message and then rebinding.

Query pages carry stable IDs and opaque cursors bound to the target and filters.
Merge pages with live facts without duplicates or skipped items. Settings
distinguish saved values, effective values, and restart requirements. Workspace
results name the version and diff comparison bases. Responses match the request
ID.

Mutations define receipts and redelivery behavior. Never retry blindly after
losing a response. [Status](status.md#outstanding-acceptance) records remaining
acceptance.

## Tools and access

Tools and access is a read-only work-area view reached through `/tools`, Status,
or Settings. It names the Session and directory and first shows its effective
tool selection. Explain that the execution environment determines resource permissions.
Link to Edit access in current-Session settings. Choosing
a tool row only inspects it. Draft conversations show candidate values and
backend defaults as such, without claiming Session-specific availability.

Below the tool-selection summary, a searchable list groups tools and activated package or
MCP sources. Each tool names its description, source when known, current
availability, and a supplied unavailability reason. Keep three facts distinct:

- Selected tools describe the Session binding.
- Available tools satisfy the host's registry and binding checks now.
- Offered tools describe a particular model request's declarations, which may
  be a smaller discovery selection. This view does not claim that a tool was
  offered, called, or present in the model's context.

Package and MCP details show the host's activation result and retained notices.
An activated Skill is not necessarily loaded into a model request. A mounted MCP
server is not a promise of current network health. Opening or refreshing this
view does not connect to a server, load a Skill into context, execute a tool, or
request a model. Display supported plugin components through their actual
activation sources. Do not infer a package marketplace from directories.

Use the local [capability inspection
query](client.md#capability-inspection-query), not client filesystem scans,
model-issued discovery, or inference from configuration. If the backend cannot
report a source or reason, label that part unavailable. Cached results identify
their Session and freshness. Changed bindings invalidate availability while
preserving the selected tool identity. Late responses for an older inspection
cannot replace it. Loading, empty, unavailable, and failed states remain
distinct, with explicit Refresh and Back.

## Settings

Settings is a scrollable work-area form for model connection, tools/access, and
local interface preferences. State the scope and use explicit Apply. Advanced
fields and credentials follow [configuration](layout-and-config.md), with no
credentials in history.

Keep focused fields and errors visible. Hidden or read-only controls are not Tab
stops. Nested choices return to their field. Unapplied values retain their
original scope across navigation and resize.

Default settings and connection setup share edited fields within the originating conversation.
Save submits only those fields. An empty optional field clears its saved value.
When the configuration version changes, show the current saved values beside the retained edits.
The user can explicitly keep edits against that version or discard them.
Saving never clears edits made while waiting for the response.

While a configuration save is pending, show its progress instead of another save button.
Repeated activation does not send another write, including from another conversation in the same client.
The response confirms or rejects that save; new edits remain available for later submission.

Opening connection setup reads current saved settings. It does not reuse the startup snapshot.
Refresh saved settings rereads configuration without changing the draft's reviewed version.
Successful saves update visible and covered configuration panels, including panels opened from another conversation.
Outstanding editor refreshes finish with that confirmed snapshot; their late results cannot replace it or report obsolete failures.
Refresh after confirmation reads configuration again.
Saving or discarding default edits leaves the Session editor open with its text unchanged.

`/model` is a short choice for the current Session or unsent conversation. Show
model and supported reasoning effort together, with current, candidate, and
saved default distinguished. Supplied descriptions and unavailable reasons are
visible. Do not invent capability rankings.

An acceptance label such as `Use in this Session` names the effect. More
configuration opens Settings, closing the menu. Enter never silently changes
new-Session defaults. Pending/rejected choices stay separate from effective
bindings and remain available for explicit retry.

Interface settings can show, hide, reorder, or reset optional model, effort,
context, token, and budget fields. Current-Session identity, execution, and
connection problems remain visible. Default optional content includes the model.

Optional fields use spare space under the [footer rules](#screen). Enabling more
fields does not create additional rows or displace a blocker. Shell target and
sharing choice remain beside its composer independently. Appearance follows
[accessibility](#appearance-and-accessibility).

A labelled form preview shows proposed appearance and status fields using
representative text, selection, failure, and current runtime values. Editing or
accepting a nested choice changes only the draft/preview. Apply changes
effective local preferences.

Closing retains the unapplied draft. Discard restores it from effective values.
Restore defaults also prepares a draft requiring Apply. Preview never executes
tools, grants authority, or requests a model response.

Applied interface preferences take effect immediately without rebinding
Sessions. Persistence is a separate asynchronous effect: show saving/failure,
serialize writes, and keep at most the latest waiting snapshot. Old completions
cannot replace newer feedback. Failed saving retains the effective preference
and offers explicit retry. Shutdown follows the local-effect contract.

Every setting names its scope and effective time. Session model/access changes
use `bind`. A running model request prevents application, so retain the choice
and explain the restriction.

Acceptance precedes success feedback. Defaults apply to new Sessions.
Restart-required changes never silently restart other work. Permissions show
selected tools, the execution environment, and relevant external-service access.

Only expose changes the backend enforces. Missing configuration means
unavailable with retry, not a permissive default.

Setup/authentication errors link to their relevant fields. A saved configuration
is not a verified working connection. Retry is explicit and never resends input.
With usable configuration, startup goes directly to the conversation. Setup and
return preserve work under the shared navigation contract.

## Selection and copying

Conversation text and composer text support ordinary
left-button selection, with visible highlighting during the gesture.
Conversation text includes generated activity summaries, meaningful headings,
commands, paths, attachment descriptions, and errors, even when details are
folded. Diagnostic values are selectable in their reader.
A view that supports text selection owns its selection and follows the rules below.
Buttons, borders, and disclosure glyphs are controls or decorations, not text
sources.

A list's selected row identifies an item for inspection or action.
List labels can remain controls; arbitrary label selection is optional.
The compact status row exposes full values in Status. These
controls need no second, screen-wide application selection mode. Use the
terminal's mouse pointer without an additional cursor following it. Pointer
movement and wheel scrolling do not change keyboard focus.

A click or explicit navigation key does. Background updates never do. A focused
read-only text view has a visible reading cursor. Arrows move it. PageUp/Down
move by a viewport. Ctrl+Home/End reach the start or end, loading history as
needed.

The viewport follows the cursor vertically and horizontally, including inside
wide code blocks, tables, and diffs. Shift+arrows extend selection where
supported. Space starts a selection at the cursor, ordinary navigation extends
it, and Space finishes it. Esc clears it. Keyboard selection uses an explicit
Copy or Add to message action, available through `/` or the reader's Actions
button. These keys edit text normally when the composer has focus.

| gesture | behavior |
|---|---|
| drag over text | select visible text across summaries, bodies, and message blocks; cross blank separators and scroll at the view edge |
| release a nonempty text selection | automatically copy the selection as plain text |
| double-click text | select a word and copy it |
| right-click with a nonempty text selection | Copy the selection directly. After confirmed success, clear that selection and preserve the reading position. This works with automatic copying disabled. |
| right-click without a text selection | Do nothing; preserve the reading cursor and viewport. |
| click the editor | focus it and place the cursor |
| click unused conversation space | focus the composer without moving its cursor |
| click a control or link | perform its labelled action; dragging to select does not activate it |
| scroll wheel | scroll the pointed conversation, editor, or open panel without changing keyboard focus |

Copy on selection is enabled by default and can be disabled in interface
preferences. A completed, nonempty mouse selection copies once. Empty clicks,
streaming, redraws, and programmatic selection changes do not write the
clipboard. Selecting text focuses its view for reading. Clicking the composer
resumes editing. Neither selection nor copying submits input or interrupts
execution.

Copying preserves the reading position. Returning to latest is a separate
action. Automatic copying retains the selection.

Right-click copying clears only the selection that initiated the copy after
confirmed clipboard success. Failure keeps the selection for retry, and a late
result cannot clear a new selection. Do not give Enter a hidden copy-and-follow
behavior in a reader. Its meaning follows the focused control and the existing
key contract.

A selected-text action menu offers Copy selection and Add to message. The
ordinary message menu offers one Copy message action, Add to message, and
Details. Code adds Copy code. Expandable output adds Expand or collapse. Tool
projections label their copy as displayed output.

Copying closes the menu and returns to its origin. Content previews,
attachments, raw records, and specialized copy actions belong in Details rather
than the ordinary menu. Message and reader actions name their copy scope:
selected text, complete message, code block, or displayed output where
available. A code-block action copies its literal content without surrounding
fences or line numbers.

Copy selection includes exactly the selected readable text, including generated
summaries. It never includes a folded body, undisplayed metadata, or newly
loaded text outside that range. Copy retained Markdown and raw-record actions
use the record's source, without generated summaries. If the user adds a
generated or mixed excerpt to a message, identify it as display text. Do not
label it an exact extract of a tool result or model request.

Copying alone never attaches context. Keep `/copy` as the direct last-reply
action defined below. Opening a chooser must not become an obligatory extra
step. A collapsed or paged preview is not a complete copy source. Fetch the
required retained content or report its absence, without silently substituting
another reply or current workspace file.

Copy composer text exactly, including literal Markdown. Copy rendered
conversation text without UI decorations or hidden formatting markers. Retain
code indentation, punctuation, and literal formulas. Preserve real newlines,
omit display-only soft wraps, and separate selected messages with a blank line.
Selection boundaries never split a user-perceived character, including combining
sequences and joined emoji. Screen columns and text offsets are distinct.

Distinguish control hits from text positions. A textual heading or summary owns
its own selectable range. Never turn its position into offset zero of the body.

Store endpoints by stable item and text-region identity with character ranges,
rather than screen coordinates. Source text maps to its original record.
Generated text maps to the displayed projection. Highlight and copy use the same
ranges, including after restoring a bookmark.

New messages, expanded bodies, and loaded pages do not silently join an existing
selection. Keep item identity through stream confirmation. Reflow preserves the
same selected text. Appending characters neither clears nor extends it. If
streamed code points complete the last selected character, include the whole
character without extending selection to subsequent characters.

If selected text is replaced or its region disappears, clear the affected
selection. Report the change. An update to an unselected summary must not clear
selected body text. Interrupted text retains its selection under the [stream
lifecycle](client.md#outbound-objects). Never transfer selection to a retry.
These updates do not change the clipboard.

Keep selected content available while paging. When a drag reaches beyond loaded
history, load the next page before extending the range. Report unavailable
content instead of skipping it. Copy from the selected text ranges, not the
terminal cell buffer.

The client copies to the system clipboard used by other desktop applications.
Under WSL, that includes the Windows clipboard. Ordinary application selection
does not require a terminal modifier or a change to terminal settings. Preserve
the terminal's native selection override as an alternative for selecting the
visible screen. Its copying behavior follows the terminal's own settings.

If clipboard access fails, retain the selection, report the failure, and explain
the available manual alternative. While an accepted copy is pending, show
Copying. Then show brief success or failure at its source.

Do not displace an unresolved execution problem. Report success only after the
supported clipboard mechanism confirms the write.
If an optional terminal clipboard transport is added, distinguish a sent request from a confirmed write.

Keep late feedback tied to the original copy and conversation.
Bracketed paste enters the draft without sending.

## Keys and commands

Every operation is reachable by keyboard through command suggestions or visible
controls. It need not have its own shortcut. Tab moves through controls, text
views, and the composer. Shift+Tab reverses direction. With a picker open,
traversal stays inside it.

While command suggestions are visible, Tab completes the selected name unless another action owns that key.
A reassigned Tab follows its configured action. The hints omit unavailable Tab completion.

The read-only status row takes no keyboard focus. Lists use arrows and Enter,
and file trees use Left/Right to collapse or expand. The Session overview uses
its explicit list and child-disclosure rules. Text views use the [reading and
selection rules](#selection-and-copying). Command suggestions include actions
for the selected message and open file, with the target named in the entry.

Readers also have an Actions button. Keyboard actions expose links, copying, references, attachments, and settings operations.
Menus keep focus until dismissed, then restore their origin.
Right-click only copies an existing text selection. Without a selection, it leaves the reading state unchanged.

| key | effect |
|---|---|
| Enter | run the selected command suggestion, otherwise send a message or execute in Shell mode; apply the focused panel action |
| Alt+Enter | newline inside the editor |
| Esc | Dismiss the active interaction first, or return focus to the composer. From the composer, interrupt running work without clearing the draft. Leave idle Shell mode. From an empty, idle message composer, press twice to edit a previous prompt. |
| Ctrl+C | Dismiss command suggestions, a menu, browser, or utility view first. Otherwise, interrupt execution, clear composer text, or exit an empty composer under the rules below. |
| Ctrl+D | Exit from an empty, focused conversation composer with no unsent references or open picker. Otherwise, delete the character at the cursor in a focused editor. |
| Tab, Shift+Tab | move between visible controls and reading areas; stay inside an open menu; Tab completes a visible command suggestion |
| Up, Down | If command suggestions are visible, select one. Otherwise, navigate the focused list or editor, or browse history from an empty composer. |
| Left, Right | Move by a user-perceived character in an editor. Without Shift, collapse a selection to its corresponding edge. The guarded empty-composer Left entry opens Sessions. |
| Ctrl+Left, Ctrl+Right | move by a word in an editor |
| Shift+arrows | extend the focused editor or reader selection when the terminal reports the chord; never replace text with a recalled input |
| Home, End | reach the current logical editor line boundary; Ctrl+Home/End reach the draft boundary |
| Ctrl+A, Ctrl+E | move to the start or end of the current editor line |
| Ctrl+U, Ctrl+K | remove text before or after the cursor on the current line, with undo |
| Ctrl+W | remove the preceding word, with undo |
| Ctrl+_ | undo the last editor change |

Ctrl+C cancels the current UI interaction before affecting execution. In command
suggestions, Ctrl+C hides the list and keeps the text. In a picker or Settings,
it returns to the originating view.

It preserves unsaved fields and the conversation draft. Fullscreen browsers and
Help/Status/Warnings readers follow the same return rule before execution
controls. This rule is the same whether focus is in a field, list, or button. An
active inline edit closes before its containing view.

In the conversation, Ctrl+C preserves the draft.
In message mode, it interrupts the selected Session's agent.
In Shell mode, it interrupts that Session's user command. While interruption
is pending, another press cannot clear input or exit. When idle, Ctrl+C clears
the focused composer's text with undo, or exits from an empty composer.

Browsers, utility readers, Settings, and menus cannot trigger keyboard exit.
Unsent references prevent both Ctrl+C and Ctrl+D from exiting. Offer sending,
removal, or explicit `/quit`. Copying follows the separate [selection
rules](#selection-and-copying), never Ctrl+C.

Up starts history browsing from an empty composer. Down past the newest entry
restores the empty draft. Further history navigation from a nonempty recalled
entry requires three conditions. Its text must be unchanged. No text selection
can be active.

The cursor must be at the start or end of the entire draft. Moving inside that
text restores ordinary vertical movement without losing the history position.
Editing it ends browsing.

Reaching a boundary in a newly typed or edited draft never starts history
browsing. Message history uses complete text from the current Session's loaded
inputs. References are not reattached. Shell history uses commands run in this
client and retained command metadata.

The two modes do not mix histories. Ctrl+U and Ctrl+K stop at the current line
boundary and do nothing when already at that boundary.

Direction keys belong to the focused interaction, not to the screen as a whole:

| focused state | Up and Down | Left and Right |
|---|---|---|
| ordinary composer text | Move through displayed rows, including soft wraps. At the first or last displayed row, reach the start or end of the draft. | move through characters; keep editing focus |
| eligible history recall | select older or newer input under the boundary rule above; never submit it | move into the recalled text for editing |
| command or file completion | select a candidate without changing the draft; Enter explicitly accepts | edit the token in the composer; do not switch an implicit category or accept a candidate |
| list or tree in a picker | move the selected item, retaining its identity through refresh | expand or collapse a focused tree; an ordinary list does not acquire a hidden editing mode |
| reference control | follow that control's declared navigation; removal requires its explicit action | do not enter or remove references as a side effect of reaching a text boundary |
| conversation or file reader | move its reading cursor under the selection rules | move its reading cursor or horizontally inspect wide content |

The empty-composer Left entry follows the explicit [Session navigation
conditions](#sessions). Otherwise only the focused state consumes a direction
key. Moving an editor cursor never scrolls the conversation or focuses an
attachment. Modal fields retain editor movement. Their surrounding list handles
arrows only when it owns focus. Completion candidates may use arrows while the
composer keeps its insertion cursor, but dismissal immediately restores ordinary
editor movement.

Vertical editing preserves a preferred display column across consecutive Up/Down
presses. Passing through a shorter row clamps the current cursor without losing
that preferred column for the next longer row. Horizontal movement, an explicit
cursor placement, or a text edit resets it.

Use terminal cells and grapheme boundaries, not UTF-16 offsets, for this
calculation. Resizing recomputes wrapped rows and keeps the same source cursor.
Scrolling the editor only reveals that cursor. These rules also apply to
multiline fields outside the main composer.

In message mode, `/` starts [command completion](#pickers-and-actions) at the
start of the editor. To insert a command before an existing draft, move to the
start first. Shell mode treats `/` as shell input.

Use one action registry for names, purposes, direct slash spellings,
availability, and handlers. Match both names and slash spellings. List common
actions first.

Show each action's target and explain unavailability. Files remains available
through the action picker. `/diff` opens Changes. Stop cancels the named
Session. `/quit` and guarded Ctrl+C/Ctrl+D exits follow the selected launch mode under [Application lifetime](client.md#application-lifetime).
There is no double-press exit gesture.

An attached client's exit disconnects its subscription and cleans up only its own terminal and local user commands.
Its terminal closure or termination signal does not shut down the shared host.

Standalone exit and Quit agent stop host admission and dispatch immediately.
Cancel owned model requests, tools, and child agents.
Within a bounded interval, save observations and unfinished Goals and clean up owned execution.
Restore the exiting client's terminal and clean up its local user commands.
Host termination requests this shutdown when the signal is delivered.
Forced termination may bypass cleanup and final writes.

If recovered messages or a retained newer draft contain unsaved content,
empty-composer keyboard exit keeps the client open. It opens Warnings with
recovery actions and explains explicit `/quit`. While exit is pending, keep new
message drafts without submitting them.

Keep focus visible and controls operable by mouse and keyboard. `/help` shows
effective keys, grouped by editing, conversation reading, navigation, and work
controls. Identify the context in which an action is available.

A reader action must not look usable in the composer. Reflow groups into fewer
columns as width shrinks and retain vertical scrolling. Return restores the
originating view and draft. Basic operation does not require enhanced keyboard
protocols.

Interface preferences map each action to one or more keys and can restore
defaults. Region jumps and contextual-action shortcuts are optional and unbound
by default. Ordinary use does not require function keys or extra combinations.
Reject bindings that compete in a shared focus context. Include editing keys in
panel fields and application keys available everywhere. Normalize terminal
aliases such as Ctrl+I/Tab and Ctrl+M/Enter before checking conflicts.

A key invokes one action. Buttons, commands, and key bindings share action
handlers. Show effective bindings in `/help` and use the [contextual hint
rules](#contextual-key-hints) in panels. If a terminal cannot distinguish a
configured chord, explain that limitation and retain a usable binding.

### Contextual key hints

Derive hints from the same focus, mode, bindings, and action availability used
to dispatch input. A hint describes the current action of the key. Examples
include accepting suggestions, choosing references, sending messages, executing
shell commands, and applying panel actions. Update hints in the same state
transition as that context. A retained selection in another region must not
determine them.

Use the footer's supporting row for conversation hints.
Other panels can use a local hint or the bindings listed in `/help`.
Do not add a separate hint strip alongside
the footer's notice row. If space is limited, prefer the primary action and the
dismiss or interrupt action.

Keep the full list in `/help`. Resolve Ctrl+C through the dismissal and
interruption rules before labelling it. If it dismisses a picker, do not
advertise agent cancellation. Apply the same rule when it interrupts a local
shell.

Show effective bindings rather than hard-coded defaults. Omit unavailable
operations from key hints. Command suggestions retain them with reasons for
discoverability. Hints describe existing actions and do not introduce another
toolbar, mode, or shortcut set.

### Direct commands

Common actions have these direct commands:

| command | action |
|---|---|
| `/clear` | start an empty conversation; keep history and running work; choose directory and model before sending |
| `/sessions` | find and switch Sessions in one list |
| `/rename [title]` | edit or set the current Session's display title |
| `/status` | inspect current Session, connection, model, and usage details |
| `/tools` | inspect selected tools, available capabilities, activation sources, and access scope |
| `/warnings` | inspect unresolved notices and failures |
| `/diff` | open the Changes browser for the current workspace |
| `/search` | search the current conversation |
| `/model` | choose a model and supported reasoning effort |
| `/copy` | copy the latest completed agent reply in the current Session |
| `/rewind` | choose a previous prompt, rewind before its turn, and restore it for editing |
| `/fork` | create and select a new Session from the current conversation |
| `/compact` | request context compaction directly |
| `/goal` | inspect the objective, decision, and observations; explicitly edit, resume, or clear continued work |
| `/settings` | edit current-Session settings, defaults, and interface preferences with explicit scope |
| `/help` | show effective shortcuts and basic interaction guidance |
| `/quit` | exit standalone mode and stop its Runtime, or close an attached TUI without stopping the shared host |

Other actions remain searchable through the action menu or available in Status.
Entries can also offer shortcuts to their relevant actions.
Session actions offer Pause, Resume, Stop, and Close according to state.
Pause, Resume, Stop, and Compact execute when selected, without an additional confirmation page.
Close retains confirmation because it ends the Session.
Goal reactivation has its own action; explain that Session resume preserves a terminal Goal decision.
Explain that Close ends the selected Session and Quit agent stops the connected host.
Client exit follows the selected launch mode.

Session settings links to access, goal, and budget controls in their owning views.
Message and call details open from their entries.
Recovery identifies the blocked operation and its evidence before an explicit action.

Use pickers and labelled fields rather than requiring selectors, operation IDs, or
JSON. Session selection is local. Execution controls still use the existing
protocol and authority checks. Explain that controls are unavailable for ended
Sessions and that Resume needs a paused, stopped, or blocked Session. Keep Pause and Stop
available for other established Sessions.

An idle snapshot does not rule out future work or pending completions. Pause can
establish a local pause even when resource or parent state already prevents
execution. The backend remains authoritative when a control is applied.

`/clear` switches the fullscreen conversation view to an empty local draft. It
does not delete history, erase terminal scrollback, cancel execution, or send a
model request. Previous Sessions remain available through `/sessions`. `/status`
and `/warnings` read the local snapshot and remain available while disconnected.
Connection status distinguishes stale execution information.
`/compact` requires an established Session and requests compaction directly.
`/goal` opens its editor; changes require explicit submission.

`/copy` copies the retained Markdown source of the most recent committed agent
reply, excluding reasoning, tool output, and UI decorations. It does not copy an
unfinished stream or call a model. Show `Copy last reply` in the command list.

After success, show a brief `Copied` confirmation without opening a detail view.
Load referenced content when needed. Report missing replies, unavailable
content, or clipboard failure without claiming success. Copying another reply or
a text range uses that item's Copy action.

`!<command>` uses the client-side [shell mode](#user-shell-commands), not a
slash command or a model tool call.
