# Terminal client

This document defines interaction behavior. [Client architecture](client-architecture.md)
owns state and rendering boundaries; [Client protocol](client.md) owns operation fields.
[Client acceptance](client-acceptance.md) defines regression journeys and real-terminal checks.
[Status](status.md#client-architecture) records implementation and acceptance gaps.
Use [README](../README.md) for launch and [keys and commands](#keys-and-commands) for controls.

Standalone launch owns Runtime; `/quit` stops it. An attached client leaves its shared
host running when it closes. `/quit-agent` stops that host and all its Sessions.
Each window owns its drafts, selection, and reading position. Shared Session updates
never imply another execution loop or authority to redirect an action.

## Scope

The required workflow is compose, send, inspect progress and retained evidence, control
work, and recover after interruption. Preserve drafts, request identities, explicit
targets, and source completeness. Keyboard access, selectable conversation text,
copyable diagnostics, and native clipboard access are baseline requirements.

File trees and excerpt capture are optional; path or attachment input, source inspection,
and read-only diffs remain baseline. Arbitrary selection in every panel, folded paste,
timing-based paste detection, custom palettes, and OSC 52 are optional extensions.
Qualify each claimed operating system, terminal, and assistive technology combination.

## User journey

Editing, reading, and execution remain independent. Inspection never commits an action.
Sending, capture, configuration, and execution controls require explicit acceptance.
Consumed input reaches one interaction owner. Navigation and background updates preserve
local editing and reading state unless their source becomes invalid.

Show the outcome, target, and supported next action before long diagnostics.
Admission, execution, retained content, and model-context inclusion are separate facts.
A model question, process exit, or completed child report does not establish task success.

## Screen

| task | surface |
|---|---|
| compose and direct work | conversation, full-width composer, compact footer |
| find Sessions, files, changes, or history | fullscreen browser with search, stable selection, and return |
| inspect sustained content | work-area reader; short results use disclosure |
| change settings | scoped form with explicit Apply |
| choose a value or action | anchored menu or inline editor |
| complete input | suggestions above the composer, retaining editor focus |

Work-area views keep the composer available. Browsers cover it and preserve its state.
Opening a reader requires an action; new output never changes its inspected object.
Settings, Status, Help, and nested choices retain their return origin. Back to conversation
is a separate destination. Files and Changes are filters of one browser.

The footer has one context row and at most one supporting row. Identity, directory,
connection problems, and attention take priority over optional model, effort, and estimated
context fields. Keep complete values in Status; missing values are unavailable, not zero.
Shorten paths in the middle without losing the basename or the supporting row.
A context percentage requires both an estimate and a known window.

The supporting row shows recovery, then contextual actions, then discovery hints.
Hints follow the focused surface. Passive status is not a Tab stop; its actions are controls.
An empty eligible composer can show Left: Sessions, Up: History, and `/` commands.
A nonempty draft shows its Send binding; restrictions show their reason and a Status action.

The composer has a visible prompt and focus cue without a title or side border.
Startup focuses it and adds no synthetic history or introductory message.
Initialization or configuration failure keeps it editable and explains why Send is unavailable.
Opening saved work or saving settings never submits its draft.
Git metadata uses bounded asynchronous reads in the selected directory, never rendering I/O.
Late branch results must match their Session and directory; omit unavailable metadata.

### Visual roles and shared components

Use consistent roles for content, focus, list selection, text selection, activity, attention,
failure, and recorded success. Labels and markers carry meaning without color.
Focus, selection, and activity may coexist. Loading, empty, failed, and unavailable are distinct.

User messages start with `>`; replies use a bullet, or `*` with Simple symbols.
Reasoning stays labelled and separate. Tool headers use the host's Call summary:
state, action, subject, and outcome. Missing summaries fall back to the tool name.
The client uses one generic argument/result formatter and never branches on tool names.
Keep long arguments and technical metadata in Diagnostics.

Disclosures, links, and controls have their own hit targets. Selecting a summary never
activates it. Diff signs, links, focus, and selections remain distinguishable together.

### Symbols and text layout

Unicode is the default; Simple symbols replaces interface decoration with ASCII.
It never rewrites content, paths, copied text, or model output. No icon font is required.
Changing symbols recomputes layout while preserving source selection and drafts.

Measure terminal cells and clip only at grapheme boundaries, reserving omission markers.
Wrap prose at language boundaries where possible; keep code, diffs, and paths literal.
Copies retain original whitespace, punctuation, and newlines rather than soft wraps.

### Appearance and accessibility

Appearance defaults to Auto. Explicit high-contrast dark/light appearances override it.
Color Off uses terminal-default colors with labels, emphasis, underline, and reverse selection;
it retains the chosen appearance for later use. Symbols are independent.
Preview, Apply, persistence, and failure follow [Settings](#settings).

Unknown backgrounds retain terminal-default text and surfaces with named ANSI accents.
Do not assume darkness or claim measured contrast for transparency or custom indexed colors.
For known output colors, target 4.5:1 text contrast and 3:1 necessary control/focus indicators,
including palette reduction, code, diffs, and selected text. Terminal bold is not a larger font.

Focus must remain visible through resize and overlays. Essential information cannot depend
only on color, hover, motion, or font. Disabling motion preserves information.
Screen-reader support requires named-environment acceptance: control/value discovery,
reading order, errors, selection, expansion, status, and usable stream announcements.
A cell grid, JSONL access, or keyboard-only test alone does not establish accessibility.

### Status and recovery feedback

| fact | behavior |
|---|---|
| delivery | identify pending, rejected, or unknown admission beside its message/recovery |
| execution | distinguish running, waiting, interruption, cancellation, and unknown effects |
| attention/failure | retain target, reason, diagnostics, and only supported recovery |
| stale results | retain their original query and label the pending or failed refresh |

Update routine progress in place. Never infer percentages or stalls from elapsed time or prose.
Unresolved failures and required actions outrank progress; current-action blockers outrank
other selected-Session conditions, then other Sessions. Equal-priority announcements stay stable.
Conditions retain operation and occurrence identities; late success cannot clear a newer failure.

Status and Warnings inspect without resolving. Hide notice suppresses announcements while
keeping details reachable, until the required action or severity changes.
Admission retry reuses identity and payload; retrying a read never reruns a tool.
Reconnect refreshes facts without replaying mutations. Every action reports pending state or refusal.

### Status details

Status is a read-only selectable reader, grouped as identity/execution, work/attention,
model/context, usage/budget, Goal, and authority. Use authoritative snapshots and recorded
operations; label disconnected values last known. Local drafts show candidate settings without
fabricated Session IDs or usage. Context estimates and reserved token charges are not bills.

Keep full directories, IDs, source links, and diagnostics accessible. Opening linked inspection
retains Status as the return target; missing sources fail locally without blocking other groups.
Opening or copying Status starts no model/provider request.

### Waiting and immediate feedback

Local edits, focus, and selection respond locally. Accepted asynchronous work shows pending
state on the next frame, or its result directly if already available; no artificial loading delay.
Waiting preserves the target, reported phase/reason, return path, and supported cancellation.
Leaving a view does not cancel execution or create a retry policy.

### Content provenance and completeness

| content condition | required meaning |
|---|---|
| folded or shortened | retained source unchanged; disclosure reveals loaded content |
| paged or unloaded | identify loaded range and offer further reads |
| capture/retention truncation | discarded bytes cannot be restored by expansion |
| unavailable retained content | report it; never substitute the current file |
| current workspace content | identify path/version; Refresh is a new observation |
| capture or retained result | preserve observed source; inspection never recaptures |
| stale query | name original query and refresh state |

An absent total is unknown. An ellipsis alone cannot express completeness.
Copies name selection, excerpt, displayed output, or retained-source scope when ambiguous.
A failed full-content copy never falls back to partial text, a summary, or a different source.

### Pickers and actions

`/` at the start of a message opens at most eight suggestions above the composer.
Keep one action list, showing purpose, target, and unavailability reasons.
Up/Down selects, Tab completes without running, and Enter/click accepts.
Esc hides suggestions until that command token changes. Acceptance removes only the prefix
through the cursor and preserves its suffix. Unknown commands fail locally; paste stays literal.

Browsers preserve stable row identity, query, selection, details, and scroll through refresh.
Highlighting never activates or captures an object. Keep one transient menu and consume
outside-dismissal clicks. Esc/Ctrl+C dismiss without applying or interrupting execution.
Nested choices return to their field. Later navigation supersedes an obsolete return origin.
If the origin disappears, retain surviving drafts and resolve focus within its region first.

Ordinary navigation and exit need no extra confirmation. Consequential actions explain their
actual target, scope, and effect in the owning view before explicit acceptance.

### Fullscreen context and feedback

Browsers retain Session/workspace identity, connection problems, attention, and keyboard
routes to inspection. Background updates cannot reorder rows under the pointer or change the
action target. Shorten secondary metadata before required identity, problems, or controls.

### Available space

Allocate actual footer, composer, reference, and Shell controls before the work area.
Reclaim decorative margins and symmetric input padding before required controls.
The composer grows from one to six text rows, earlier capped to retain four work rows.
Focus-only changes do not change its allocated height.
If the compact view cannot fit its active control and one work row, show a resize notice
while keeping interruption available and preserving state.

| available content space | reader arrangement |
|---|---|
| at least 109 columns and 10 rows | conversation left, roughly 40% bounded to 48–84 columns; at least 60 reader columns and one separator |
| otherwise at least 21 rows | conversation above, roughly 40%; at least eight conversation rows, twelve reader rows, and one separator |
| otherwise | one full-width reading region |

These are initial layout rules, not platform guarantees. Wide content scrolls horizontally.
Resize preserves source cursor, selection, inspected object, and active reading region.
When a split collapses, prefer its focused region or the last reading region if editing.
Expanding restores an open reader without stealing focus. Back to conversation closes it
but retains its source for reopening.

### Reading and updates

Streams confirm in place without duplicate entries. Commentary, visible reasoning, and tool
results retain their identities. Follow new output only at the bottom without a text selection.
Reading older output preserves its anchor and shows Jump to latest; explicit return resumes following.
Admission, copying, and menu dismissal never jump there implicitly.

Search belongs to the selected Session and includes retained hidden reasoning/tool details.
Reveal expands its source and highlights the match; return restores query, folds, and anchor.
Paged searches distinguish unavailable matches, incomplete scans, exhaustion, and failure.

### Attention and decisions

Ordinary model questions remain conversation text. Structured questions use the Question panel
under [input controls](#input-and-session-controls); never derive fields or authority from prose.
Background attention neither selects another Session nor opens a modal over editing.
Sessions offers a Needs attention filter and an explicit source/reason action.
Unresolved or missing sources remain labelled rather than guessed or marked resolved.

Approval follows [tool authority](tool-interface.md#authority), bound to the exact proposed
action and scope. A short affirmative message is not a general grant.
Review, approval, and execution outcomes remain distinct. Esc, hiding a notice, stopping work,
and declining a proposal have different effects. Unknown results retain arguments,
observations, and inspection handles; user evidence cannot fabricate a confirmed tool return.

## Conversation details

| content | default / inspection |
|---|---|
| messages/replies | readable prose; Details exposes retained source/provenance |
| tool output and visible reasoning | up to 20 wrapped body rows; disclose remaining loaded text |
| references/attachments | meaningful name or preview; read retained content explicitly |
| failures/required actions | visible reason even while folded; full diagnostics and supported recovery |

The 20-row bound excludes headers and disclosure controls. Hidden-row counts describe loaded
content only. Streaming preserves expansion; it cannot hide a preview already shown.
Distinct structured parts remain in source order even when their text is identical.
Full reads replace the matching preview; missing/nontext parts stay accurately labelled.

Host commands retain one entry through review and execution. Show literal command, directory,
account access scope, requested/recorded reasons, approval state, and separate execution outcome.
Reviewed stdin/EOF retain the launch scope. Reviewer records remain inspectable without becoming
assistant replies on reload. [Tool authorization](tool-interface.md#tool-authorization) owns validity.

Keep technical metadata, ranges, arguments, and raw records in Diagnostics unless they explain
an immediate failure or limit. Inspection uses source records, never reconstructed display cells.
Display never changes model-context selection; a fully displayed item can still enter a request
only as a reference or preview. Loading, disclosure, and copying never rerun work.

## Input and Session controls

Each conversation owns message and Shell drafts, including text, references, cursor, selection,
and undo history. Completion and input recall operate on that editor rather than replacement copies.
Submission captures its payload/reference versions before clearing only the matching draft revision.

Retain the submitted editor until admission resolves. Rejection/uncertainty restores it only if
its cleared editor remains untouched. Otherwise preserve newer typing and show a separate recovery.
Restore swaps editors/references and retains the newer draft for Return to newer draft.
Keep each request's recovery and identity separate; finish a return before restoring another recovery.
Client-local drafts/recoveries do not promise survival after process exit.

Bracketed paste is one literal undoable insertion, including `/`, `!`, `@`, and newlines.
Rejected paste inserts nothing; ordinary keys without paste markers cannot promise this distinction.
An oversized message draft stays editable with references and undo intact; submission checks
its complete UTF-8 byte limit. Editing a draft larger than that limit is permitted.

| input | behavior |
|---|---|
| `/` at message start | command completion; Shell mode keeps it literal |
| `!` at composer start | enter local Shell mode; both modes retain their own drafts |
| `@` at message start or after whitespace | permitted file-name completion, except code/paste/Shell; capture before attachment |
| `#` | ordinary text |
| Enter | accept active choice first; otherwise send to idle or running Session for a later request |

File completion replaces only its token, preserves suffix/cursor/references, and never sends the
message. Dismissal belongs to that token occurrence. Late responses must match conversation,
directory, query, and editor revision. An unselected path remains literal text.

Structured questions show the oldest unanswered question and this client's unconfirmed answers.
A new question opens automatically only with an empty composer and no other panel.
Choice selection and free-text answer drafts are separate from message drafts.
Up/Down selects, Enter submits, Tab reaches the reader/free-text field, and Esc leaves unanswered.
Resolved questions preserve unsent text and disable new submissions. Retry after reconnect uses
the original answer, Session, question, and request identity, even after the shared question changes.

New guidance never interrupts a model request already in flight. A receipt means admission,
not processing. Input is consumed by the topmost picker, then active completion, then editor action.
While setup/shutdown prevents submission, retain edits and show the reason.

| control | effect |
|---|---|
| Pause | prevent new dispatch; running results may still arrive |
| Resume | continue under current pause/resource/authority conditions |
| Stop | cancel selected Session and owned descendants; no rollback promise |
| close attached client | release client connection/terminal/local commands; shared host continues |
| standalone exit / Quit agent | stop host admission/dispatch, save unfinished work, bound owned cleanup |

Session resume does not reactivate a terminal Goal decision. Exit never needs a separate
confirmation merely because work is running. Report unknown effects and save failures honestly.

## User shell commands

`!` enters Shell mode. Enter runs a client-owned noninteractive command under the user's local
account/environment in the displayed, existing local directory. stdin reaches EOF immediately;
there is no PTY, terminal handoff, or interactive retry. Missing/remote/sandbox-only directories
require a local choice rather than a same-named substitution. `cd` affects that invocation only.
Model/backend output cannot launch client commands.

Shell mode persists after completion. Esc dismisses interactions, then interrupts a running
command, then returns idle Shell mode to messages. Backspace on an empty Shell draft also returns.
A Message button preserves both drafts. Stopping an agent does not stop a local command.
Normal client exit cleans up owned commands/descendants and reports unconfirmed termination.
[Process requirements](sandbox.md#host-side-adapters) define the supported owner environment.

One User shell entry retains command, host, directory, outcome, and separate stdout/stderr.
Its preview uses at most six wrapped rows, recent output while running, then a short result or
head/tail excerpt. Disclosure/copy never reruns it or changes sharing. Failed sharing remains visible.
Completion includes descendant cleanup; command exit alone cannot establish cleanup.

Sanitize terminal controls before display/sharing. Apply ordinary progress-line edits; omit
alternate-screen or ambiguous screen rewrites and mark partial capture.
Retain at most 131,072 UTF-8 bytes per stream, draining beyond that bound and marking truncation.
Live preview updates at most ten times per second and on completion. Pipes still open two seconds
after exit make the result incomplete. Preview, capture, and sharing limits are distinct.

Share with agent is the default. Capture the target and sharing choice at launch.
The observed command becomes one deduplicated context-only message, without waking the model
or changing a request in flight. Its entire text, including prefix, must fit 65,536 UTF-8 bytes;
otherwise keep it local and visibly refuse sharing instead of truncating it.
An explicit delivery retry reuses payload/identity without executing again.
A first context-only message can create a Session without a model call.

Local only keeps the record outside backend history, model context, and application logs.
It does not hide files or other command effects. Later sharing choices do not retract prior records.

## Sessions

Sessions is a fullscreen paged overview with search and directory/state filters.
Show recognizable title, workspace, recorded activity, parent/child relation, and a bounded
retained excerpt where available. Do not create a model summary or fill missing facts from another Session.
Roots summarize child activity; disclosure reveals children. Search may show a child with its parent.

Highlighting previews without retargeting the conversation. Up/Down selects; Enter or Right opens.
Child disclosure uses its own labelled control. Back/Esc/Ctrl+C retains the original target,
editor, filters, selection, and anchor. Reopening refreshes facts while preserving that view.
Prioritize attention/running/recent work on entry or explicit refresh; background changes keep row order stable.
Actions follow Session identity if rows disappear or refresh.

The empty focused composer's Left shortcut requires no text, references, selection, completion,
or paste in progress. Otherwise it remains an editing/navigation key.

A manual title overrides the first nonblank ordinary-message excerpt. Children may use their
objective; unnamed roots use New session. Collapse whitespace; naming calls no model.
`/rename [title]` uses a nonblank single line of at most 80 Unicode text elements.
Names do not change selectors, IDs, history, or model context.

New conversation stays local until its first admitted message atomically creates a root with
the chosen binding. Rejection preserves draft/settings. Opening existing roots/children exposes
recorded evidence and explicit target controls, never implicit parent mutation.
Idle children can receive authorized follow-ups; closed children remain inspectable but reject work.

## Goal and budget

Goal shows objective, revision, status, reason, and observation links; No goal is explicit.
Completion is the model's recorded judgment, not independent verification.
Show Session suspension separately. Resume uses current authority without replaying unknown actions;
Reactivate goal separately revises a completed/failed/cancelled Goal.

Editing preserves the complete objective and reviewed revision. Conflicts retain the draft
until explicit review of the current definition. Clear stops automatic continuation without
cancelling admitted effects; Stop cancels work. Child changes use parent-authorized
[follow-up controls](subagents.md), never an implicit target switch.

Budget names its root owner, total limit, charged tokens, and balance from snapshots.
Children share that ceiling; offer Open root budget without redirecting an edit.
Missing is unavailable/unconfigured, not zero. Charges include reservations, retries, compaction,
and children; this is not a monetary guarantee. New total token budget is a nonnegative integer
that cannot decrease. Refusal/uncertainty retains the proposed value; raising it clears no independent pause.

### Pending input recovery

A context-fit blocker identifies its retained message. Withdraw applies only to pending user input
under [input withdrawal](client.md#input-withdrawal); preserve and label the original afterward.
A shorter replacement is a new message. A dispatch race refuses atomically. Resume remains explicit.

### Conversation rewind and fork

With an empty idle composer, Esc twice opens previous-turn selection; `/rewind` opens it directly.
Left/Down selects older, Right/Up newer, Enter confirms, Esc cancels, and older pages remain available.
Only retained initial user-turn messages qualify.
Read the complete original text/attachments before rewind. Stale preparation, navigation, edits,
or missing content cannot change history. Acceptance restores the prepared prompt, followed by any
newer draft and its references. Rewind keeps the Session; fork creates/selects a new one.
Neither changes external files/resources.

Unconfirmed rewinds retain prepared content across reconnect and are explicitly confirmed through
the picker even if refreshed history excludes that prompt. Repeating an unconfirmed `/fork` or its
same turn action confirms the existing request instead of creating a new branch. Finish it before
choosing a different turn. Changed paths reload in all connected views without replacing their drafts.
[Conversation selection](client.md#conversation-selection) owns the shared operation.

## Workspace and review

Files/Changes share one optional browser, following the selected Session's actual directory.
Its path/search, selected identity, expanded directories, and source metadata survive navigation.
Opening a file/diff replaces only the reader; highlighting never opens or captures it.
Reader returns show unread conversation output without changing the inspected object.

Files uses path/name, Files/Changes, and Options. Enter searches; Options exposes refresh,
ignored files, browse-path, and explicit directory operations. Changes shows staged/unstaged
comparison and Git entries, including deleted/conflicted/untracked files.
Non-Git directories still browse; large previews are bounded and binary content is labelled.
Reviewing differences is not permission to execute, attribution to an agent, or checkpoint rollback.

Add to message and `@` capture selected bytes with path/range, message identity, or diff bases.
A reference is ready only after capture succeeds. Changed versioned sources require refresh or
an explicitly available snapshot. Sending retains captured bytes, never rereading the path.
A failed capture/admission retains text and references. Pending capture blocks only its originating
draft; closing its picker neither retargets it nor lets a late result close a newer picker.

Before Session creation, queries/capture use the draft directory and create no model request.
A reference authorizes its bytes, not a directory. Host reads enforce configured roots, exclusions,
link refusal, and OS access. The client does not provide editing or Git writes.

## Client operation boundary

[Client protocol](client.md#inbound-objects) owns targets, receipts, cursors, and redelivery.
Selectors may create roots; Session IDs address existing work. Missing targets are never
reinterpreted or redirected. Queries match request IDs, filters, versions, and source ranges.
Keep saved/effective/candidate settings distinct. Never blindly retry an uncertain mutation.

## Tools and access

The read-only view shows selected tools, host-reported current availability, activation sources,
reasons, and explicit Edit access. Offered model-request tools are a separate fact.
An activated Skill need not be loaded into context; an MCP mount need not be healthy now.
Inspection uses the [capability query](client.md#capability-inspection-query), not filesystem scans,
model discovery, server connections, or tool execution. Changed bindings invalidate availability;
late results cannot replace newer inspections. Drafts show candidate/default facts as such.

## Settings

Settings groups current-Session, backend-default, and interface scope with explicit Apply.
Session binding changes wait for a model boundary; refusal retains the choice.
Saved defaults apply to new Sessions, and restart-required changes never restart work implicitly.
Credentials follow [configuration](layout-and-config.md) and never enter history.

Default/setup forms share field editors and a reviewed configuration version per conversation.
Save sends only edited fields; an empty optional field clears its saved value.
Refresh replaces untouched values, preserves edits/undo, and does not silently change their reviewed version.
A changed version requires explicit keep-edits review or discard.

Each client allows one default save until its response. Saving cannot erase newer edits.
Successful writes update visible/covered configuration panels and retire obsolete editor reads;
late reads cannot replace confirmation. Failed/unknown writes keep drafts and require explicit retry.
Opening setup reads saved settings rather than startup defaults. Saving establishes neither
connection readiness nor authority and never resends input.

Model choice names Use in this Session and distinguishes effective, candidate, and default model/effort.
It never changes defaults implicitly or invents capability rankings.
Interface preview edits only a draft; Apply changes effective local preferences immediately.
Discard restores the effective value; Restore defaults still requires Apply.
Persistence is asynchronous, serialized with at most the latest waiting snapshot, and reports failure
without undoing the effective preference. Old completions cannot replace newer feedback.

## Selection and copying

Conversation/composer text supports visible pointer selection; diagnostics are selectable readers.
List selection identifies an object and need not make every label selectable. Headings and generated
summaries own their own source ranges, separate from bodies, controls, and decoration.

| gesture | behavior |
|---|---|
| drag / double-click text | select; completed nonempty selection copies once when copy-on-selection is enabled |
| right-click selected text | copy and clear only that initiating selection after confirmed success |
| right-click without selection | preserve cursor/viewport and open no menu |
| control/link click | its labelled action; a drag never activates it |
| wheel / pointer movement | scroll pointed region without changing keyboard focus |
| reader arrows, PageUp/Down, Ctrl+Home/End | reading cursor, viewport, or ends; load history as needed |
| Shift+arrows / Space | extend selection; Space starts/finishes keyboard selection |
| Esc | clear selection before closing its reading interaction |

Copy-on-selection defaults on and can be disabled. Redraw, streams, empty clicks, and programmatic
selection do not copy. A late clipboard success cannot clear a newer selection; failure preserves it.
Copy and selection preserve reading position, submit nothing, and never implicitly attach context.

Message actions expose Copy message, Add to message, Details, and applicable code/disclosure actions.
Selected text offers Copy selection and Add to message. Copies close the menu and restore its origin.
Name the scope: selection, retained Markdown, code, raw record, or displayed output.
Selection copies exactly visible selected text, including selected summaries but not folded bodies.
Retained-source copying fetches missing content or fails; it cannot substitute a preview/current file.

Copies preserve source newlines, code indentation, punctuation, and literal formulas, without
soft wraps, line numbers, fences for Copy code, or decorative markers.
Endpoints use stable item/text-region identity and grapheme boundaries, never screen coordinates.
Reflow preserves valid source selection; changed/unavailable sources invalidate it rather than
silently selecting different text. Cache eviction cannot change source identity or copy scope.
A mixed/generated attachment is labelled display text, not an exact tool/model-request extract.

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
