# Terminal client

This document defines interaction principles and controls.
[Client architecture](client-architecture.md) owns state and rendering;
[Client protocol](client.md) owns operation fields;
[Client acceptance](client-acceptance.md) owns component regression cases and real-terminal journeys.
[Status](status.md#client-architecture) records implementation and acceptance gaps.
Use [README](../README.md) to launch and [keys and commands](#keys-and-commands) for controls.

Standalone launch owns Runtime; `/quit` stops it. Closing an attached client leaves its shared host running.
`/quit-agent` stops the host and all its Sessions. Each window owns its drafts, selection, and reading position.

## Scope

The required workflow is compose, send, inspect progress and retained evidence, control work, and recover.
Preserve drafts, request identities, explicit targets, and source completeness.
Keyboard access, selectable conversation text, copyable diagnostics, and native clipboard access are baseline.

File trees and excerpt capture are optional. Path or attachment input, source inspection, and read-only diffs remain baseline.
Arbitrary selection in every panel, folded paste, timing-based paste detection, custom palettes, and OSC 52 are optional.
Qualify each claimed operating system, terminal, and assistive technology combination separately.

## Interaction principles

- Keep editing, reading, and execution independent. Inspection never submits work, captures a reference, changes authority, or starts a model request.
- Give consumed input one interaction owner. Preserve the target selected when an operation begins; navigation and late results cannot redirect it.
- Require explicit acceptance for sending, capture, configuration, and execution controls. Show the target, effect, pending state, and supported recovery.
- Distinguish admission, execution, retained content, and model-context inclusion. A process exit, answered question, or completed child report does not establish task success.
- Preserve local drafts and reading positions through navigation, refresh, resize, and shared Session updates. Invalidate a source selection only when its source changes or disappears.
- Keep literal content separate from decoration. Copy source whitespace, punctuation, and newlines; never copy soft wraps or substitute current files for retained evidence.

## Screen and reading

| task | surface |
|---|---|
| compose and direct work | conversation, full-width composer, compact footer |
| find Sessions, files, changes, or history | fullscreen browser with search, stable selection, and return |
| inspect sustained content | work-area reader; short results use disclosure |
| change settings | scoped form with explicit Apply |
| choose a value or action | anchored menu or inline editor |
| complete input | suggestions above the composer, retaining editor focus |

Work-area readers keep the composer available; fullscreen browsers preserve it while covered.
Settings, Status, Help, and nested choices retain their return origin. Back to conversation is a separate destination.
Opening a reader requires an action. New output cannot change its inspected object or steal focus.

The footer has one context row and at most one supporting row.
Identity, directory, connection problems, and attention outrank optional model, effort, and context estimates.
Keep complete values in Status. Missing values are unavailable, never zero; a percentage requires an estimate and known window.
The supporting row prioritizes recovery, contextual actions, then discovery hints. Passive status is not a Tab stop.

Startup focuses an empty composer without synthetic history. Initialization failure keeps it editable and explains Send refusal.
The composer grows from one to six text rows, capped earlier to preserve four work rows; focus alone never changes its height.
Reclaim decoration before required controls. If the compact view cannot fit a control and one work row, show a resize notice and preserve interruption.
Git labels use bounded asynchronous reads; late results must match the Session and directory.

| available content space | reader arrangement |
|---|---|
| at least 109 columns and 10 rows | conversation left, about 40% bounded to 48–84 columns; at least 60 reader columns and one separator |
| otherwise at least 21 rows | conversation above, about 40%; at least eight conversation rows, twelve reader rows, and one separator |
| otherwise | one full-width reading region |

Wide content scrolls horizontally. Collapsing a split preserves the focused or last reading region; expansion restores the reader without stealing focus.
Follow new output only at the bottom without a text selection. Reading older output preserves its anchor and exposes Jump to latest.
Only explicit return resumes following. Stream confirmation replaces previews in place without duplicate entries.
Search belongs to the selected Session, includes retained hidden reasoning/tool details, and preserves its query, folds, and anchor when returning.

Use consistent roles for content, focus, list selection, text selection, activity, attention, failure, and recorded success.
Labels carry meaning without color. User messages use `>`; replies use a bullet or `*` with Simple symbols.
Reasoning stays labelled. Tool headers use the host's state/action/subject/outcome summary, falling back to its name.
The client uses one generic argument/result formatter; technical metadata belongs in Diagnostics.
Tool output and reasoning initially show up to 20 wrapped body rows, excluding headers and disclosure controls.
Streaming preserves expansion and cannot hide an already visible preview. Distinct structured parts retain their order and identity.

Measure cells and clip at grapheme boundaries. Wrap prose at language boundaries while keeping code, paths, and diffs literal.
Simple symbols changes only interface decoration. Appearance defaults to Auto; explicit dark/light appearances override it.
Color Off retains terminal-default colors with labels, emphasis, underline, and reverse selection.
Unknown backgrounds keep default text and surfaces with named ANSI accents.
For known colors, target 4.5:1 text contrast and 3:1 required control/focus contrast, including palette reduction.
Essential information cannot depend only on color, hover, motion, or font. Keyboard and cell-grid tests alone do not establish screen-reader support.

## Feedback and retained sources

Show unresolved failures and required actions before routine progress. Update progress in place without invented percentages or stall detection.
Current-action blockers outrank other selected-Session conditions, then other Sessions; equal-priority announcements remain stable.
Conditions retain operation/occurrence identities so late success cannot clear a newer failure.
Pending work appears on the next frame, or its result appears directly when already available. Do not add an artificial loading delay.
Leaving a view neither cancels work nor creates a retry policy.

Status and Warnings inspect without resolving. Hide notice suppresses announcements until severity or required action changes, while retaining details.
Status groups identity/execution, work/attention, model/context, usage/budget, Goal, and authority. Disconnected values are last known.
Local candidates never acquire fabricated Session IDs or usage. Estimates and token reservations are not monetary bills.
Links retain the inspection return path. Missing sources fail locally without disabling other groups.

| source condition | required behavior |
|---|---|
| folded/shortened | retain source; disclose remaining loaded content |
| paged/unloaded | identify loaded range and offer further reads; unknown totals stay unknown |
| capture/retention truncation | label discarded bytes; expansion cannot recover them |
| unavailable retained content | report failure; never substitute a current file or summary |
| current workspace content | identify path/version; Refresh records a new observation |
| capture or retained result | preserve observed bytes; inspection never recaptures |
| stale query | retain the original query and pending/failed refresh state |

Full reads replace only their matching previews. Copy scope names selection, excerpt, display text, or retained source when ambiguous.
An ellipsis alone cannot describe completeness. A failed complete copy never falls back to partial or different content.
Disclosure, loading, copying, and display never rerun work or change model-context selection.
Host command review retains one entry with literal command, directory, account scope, reasons, approval, and separate execution outcome.
Reviewed stdin/EOF keep the launch scope; [tool authorization](tool-interface.md#tool-authorization) owns validity.

## Input and Session controls

Each conversation owns independent Message and Shell editors with text, references, cursor, selection, and undo.
Submission captures its payload and reference versions, then clears only the matching draft revision.
Retain the submitted editor until admission resolves. Rejection/uncertainty restores it only while that cleared editor is untouched.
Otherwise preserve newer typing and offer separate recovery. Restore and Return to newer draft swap complete editors/references without losing either.
Recoveries retain their own request identities; finish one return before restoring another. Unsaved local drafts do not survive process exit.

Bracketed paste is one literal undoable insertion, including `/`, `!`, `@`, and newlines. Rejected paste inserts nothing.
Without paste markers, ordinary keys cannot promise this distinction. Oversized drafts remain editable with references and undo intact; Send checks the full UTF-8 bound.

| input | behavior |
|---|---|
| `/` at message start | up to eight command suggestions; Up/Down selects, Tab completes, Enter/click accepts |
| `!` at composer start | enter local Shell mode, preserving both drafts |
| `@` at message start or after whitespace | permitted file completion outside code, paste, and Shell; capture before attaching |
| `#` | ordinary text |
| Enter | accept an active choice first; otherwise send guidance to the selected Session for a later request |

Completion replaces only its token through the cursor and preserves the suffix. Esc hides it until that token changes.
Late file completion must match conversation, directory, query, and editor revision. An unselected path remains literal.
Unknown commands fail locally; paste never invokes them. New guidance does not interrupt an in-flight model request.
A receipt establishes admission, not processing. Setup or shutdown refusal preserves edits.

The Question panel shows the oldest unanswered structured question, independent answer drafts, and explicit choice/free-text submission.
It opens automatically only with an empty composer and no other panel. Ordinary model prose never creates question fields or authority.
Esc leaves the question unanswered. Resolution preserves unsent text and disables new submissions.
Retry retains the original Session, question, answer, and request identity, even after the shared question changes.

| control | effect |
|---|---|
| Pause | prevent new dispatch; running results may still arrive |
| Resume | continue under current independent pause, resource, and authority conditions |
| Stop | cancel selected Session and owned descendants; no rollback promise |
| close attached client | release its connection, terminal, and local commands; shared host continues |
| standalone exit / Quit agent | stop admission/dispatch, save unfinished work, and bound owned cleanup |

Pause, Resume, Stop, and Compact execute directly. Close confirms because it ends the Session.
Session resume never reactivates a terminal Goal decision. Work in progress alone requires no exit confirmation.
Report unknown effects and failed saves honestly.

## Navigation, settings, and recovery

Browsers retain identity, query, stable selection, details, scroll, connection problems, attention, and return path.
Highlighting never opens, captures, or retargets an object. Keep one transient menu and consume outside-dismissal clicks.
Esc/Ctrl+C dismiss without applying or interrupting work. Nested choices return to their field; missing origins retain surviving drafts.
Background updates do not reorder rows under the pointer or change action targets.

Sessions is a paged overview with directory/state/search filters and recorded activity, parent/child relations, and retained excerpts.
Roots disclose children; Enter/Right opens the selected identity. Returning preserves the original conversation and editor.
The empty-composer Left shortcut requires no text, references, selection, completion, or paste.
New conversations remain local until first admission creates a root atomically. Idle children accept authorized follow-ups; closed children remain inspectable.
Names use manual titles or bounded ordinary-message/objective excerpts, never model-generated summaries.
`/rename` accepts a nonblank single line of at most 80 Unicode text elements without changing IDs or context.

Goal displays the complete objective, revision, recorded judgment, reason, and observation links.
Conflicts retain edits for explicit review. Clear stops continuation without cancelling admitted effects; Stop cancels work.
Reactivation is distinct from Session resume. Child controls use authorized [follow-up operations](subagents.md).
Budget identifies its root owner, total limit, charged tokens, and balance. Children share the root ceiling.
A new total is a nonnegative integer that cannot decrease; refusal preserves the candidate, and raising it clears no independent pause.

Withdraw applies only to retained pending user input under [input withdrawal](client.md#input-withdrawal).
A dispatch race refuses atomically. Preserve and label the original; a shorter replacement is a new message and Resume stays explicit.
Double Esc from an empty idle composer or `/rewind` opens retained initial-user-turn selection.
Rewind keeps the Session; fork creates a successor. Read complete prompt/attachments before confirmation; stale or missing preparation cannot change history.
Acceptance restores prepared content while preserving newer drafts. Neither operation changes external files.
Unconfirmed operations retain their original identity across reconnect; repeating `/fork` confirms that request instead of creating another branch.
[Conversation selection](client.md#conversation-selection) owns the shared operation.

Files/Changes share one optional browser in the selected Session's directory. Preserve its query, expanded paths, selection, and source versions.
Inspection is read-only, including Git diffs. Non-Git directories still browse; label binary data and bounded previews.
Capture selected bytes/path ranges or diff bases explicitly. Sending uses captured bytes without rereading paths.
Pending capture blocks only its originating draft; late replies cannot close a newer picker. Before Session creation, reads/capture create no model request.
Host reads enforce roots, exclusions, link refusal, and OS access. A reference grants its bytes, not a directory.

Tools shows selected tools, current host availability, activation sources, and explicit Edit access.
Inspection uses the [capability query](client.md#capability-inspection-query), without scans, model discovery, MCP connections, or tool execution.
Selected, activated, loaded, and available are distinct. Changed bindings invalidate availability; late replies cannot replace newer inspection.

Settings separates current Session, backend defaults, and interface scope, with explicit Apply.
Session changes wait for a model boundary; defaults affect new Sessions. Saving never grants authority, establishes readiness, restarts work, or resends input.
Default/setup forms share editors and a reviewed configuration version. Send only edited fields; an empty optional value clears it.
Refresh updates untouched fields and preserves edits/undo. A changed version needs explicit keep-edits review or discard.
Allow one default save per client until its response. Confirmation updates covered views without erasing newer edits; failure/uncertainty retains drafts for explicit retry.
Interface preview stays a draft until Apply. Discard restores effective values; Restore defaults still needs Apply.
Preference persistence is asynchronous and serialized, retaining only the latest waiting snapshot. Failure does not undo effective preferences.

## User shell commands

`!` runs a client-owned noninteractive command under the local account/environment in the displayed existing directory.
stdin reaches EOF immediately; there is no PTY or interactive retry. Missing, remote, or sandbox-only directories require a local choice.
`cd` affects that invocation only. Backend/model output cannot launch local commands.
Shell mode persists after completion; Esc dismisses interactions, then interrupts a command, then returns idle Shell mode to messages.
Backspace on an empty Shell draft also returns. Agent Stop does not stop a local command; client exit cleans up its owned command/descendants.
[Process requirements](sandbox.md#host-side-adapters) define the supported environment.

One entry retains command, host, directory, outcome, and separate stdout/stderr.
Preview uses at most six wrapped rows, recent live output, then a short result or head/tail excerpt.
Sanitize terminal controls, apply progress-line edits, and mark ambiguous screen rewrites as partial capture.
Retain at most 131,072 UTF-8 bytes per stream while draining excess. Preview updates at most ten times per second and at completion.
Pipes still open two seconds after exit make the result incomplete. Process exit alone does not prove descendant cleanup.

Share with agent is the default. Capture target/sharing at launch and deliver one deduplicated context-only message without waking the model.
Its complete text, including prefix, must fit 65,536 UTF-8 bytes; otherwise retain it locally and visibly refuse sharing.
Retry reuses identity/payload without rerunning the command. A first context-only message can create a Session without a model call.
Local only keeps the record outside backend history, model context, and application logs; it does not hide command effects or retract earlier records.
Disclosure and copying never rerun commands or change sharing.

## Selection and copying

Conversation/composer text supports pointer selection; Diagnostics uses selectable readers.
List selection identifies an object and need not make every label selectable. Summary/body/control source ranges stay separate.
Completed nonempty pointer selection copies once. Right-click copies and clears only that initiating selection after confirmed success.
Right-click without selection preserves cursor/viewport and opens no menu. A drag never activates a link/control.
Reader arrows, PageUp/Down, and Ctrl+Home/End move the reading cursor/viewport; Shift extends selection and Space starts/finishes it.
Wheel movement scrolls the pointed region without moving keyboard focus. Esc clears selection before leaving the reading interaction.

Redraws, streams, empty clicks, and programmatic selection never copy. Late clipboard success cannot clear a newer selection; failure preserves it.
Name the scope: selection, retained Markdown, code, raw record, or display text. A selection excludes folded bodies.
Full-source copying fetches missing content or fails. Preserve source newlines, indentation, punctuation, and formulas without soft wraps, line numbers, or decoration.
Reflow and cache eviction preserve valid source identity. Changed/unavailable content invalidates selection instead of silently choosing different text.
Selection and copying preserve reading position, submit nothing, and never implicitly attach context.

## Keys and commands

Bindings are fixed; aliases such as Ctrl+I/Tab and Ctrl+M/Enter have the same action.
Every operation is keyboard-reachable through suggestions or visible controls.
One focused interaction consumes each key. Menus retain focus until dismissal; Tab/Shift+Tab
traverse visible controls/readers and stay within an open menu. Passive status takes no focus.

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


Ctrl+C first dismisses completion, menus, browsers, Settings, or utility readers without
interrupting execution or discarding edits. In the conversation it interrupts the selected agent
or local Shell command. While interruption is pending it cannot clear or exit.
When idle it clears focused composer text with undo, or exits an empty eligible composer.
Ctrl+D exits only from an empty focused conversation composer without open interaction/references;
otherwise it deletes forward. Neither is a copy shortcut.

Unsent references, unresolved recoveries, retained newer drafts, and unconfirmed history changes
prevent guarded keyboard exit and expose recovery through Warnings. Explicit `/quit` remains available.
While exit is pending, keep new drafts without submitting them. No double-press exit gesture exists.

Up recalls history only from an empty composer or unchanged recalled text with no selection and
cursor at a draft boundary. Down beyond newest restores the empty draft. Editing ends recall;
ordinary typed text never becomes recallable merely by reaching its boundary.
Message/Shell histories remain separate and recall never reattaches references.
Vertical editing preserves the preferred display column through short rows, using graphemes/cells;
horizontal movement, edits, and explicit cursor placement reset it.

### Contextual key hints

Derive hints from the same focus, mode, bindings, and availability as dispatch.
They describe current actions, including completion, sending, reference acceptance, dismissal,
and local-shell interruption. Keep them in the supporting row or owning panel, with the full
list in Help. Omit unavailable hints; suggestions retain unavailable actions with reasons.

### Direct commands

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
| `/help` | show shortcuts and basic interaction guidance |
| `/quit-agent` | shut down the connected host and all its Sessions |
| `/quit` | exit standalone mode and stop its Runtime, or close an attached TUI without stopping the shared host |


Pause, Resume, Stop, and Compact execute when selected; Close confirms because it ends the Session.
Goal reactivation remains separate from Session resume. Backend rules remain authoritative after
selection, including controls for idle Sessions. Read-only Status/Warnings remain usable offline.

`/clear` keeps history and work; it does not erase scrollback, cancel execution, or request a model.
`/copy` obtains the latest committed agent Markdown, excluding reasoning/tool output/decorations,
and loads referenced source when necessary. It opens no chooser or model request. Report absent,
unavailable, unfinished, or failed clipboard output without claiming success.
`!<command>` is local Shell input, not a slash command or model tool.
