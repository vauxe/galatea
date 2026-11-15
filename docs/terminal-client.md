# Terminal client

This document defines interaction principles and controls.
[Client architecture](../src/Galatea.App/Tui/README.md) owns state and rendering;
[Client protocol](client.md) owns operation fields;
[Client acceptance](client-acceptance.md) owns component regression cases and real-terminal journeys.
[Status](status.md#client-architecture) records implementation and acceptance gaps.
Use [README](../README.md) to launch and [keys and commands](#keys-and-commands) for controls.

Standalone launch owns Runtime; **Quit** (`Ctrl+P`) stops it. Closing an attached client leaves its shared host running.
**Quit agent** (`Ctrl+P`) stops the host and all its Sessions. Each window owns its drafts, selection, and reading position.

## Scope

The required workflow is compose, send, inspect progress and retained evidence, control work, and recover.
Preserve drafts, request identities, explicit targets, and source completeness.
Keyboard access, selectable conversation text, copyable diagnostics, and native clipboard access are baseline.

File trees and excerpt capture are optional. Path or attachment input, source inspection, and read-only diffs remain baseline.
Arbitrary selection in every panel, folded paste, timing-based paste detection, custom palettes, and OSC 52 are optional.
Qualify each claimed operating system, terminal, and assistive technology combination separately.

## Interaction principles

Independence and ownership:

- Keep editing, reading, and execution independent. Inspection never submits work, captures a reference, changes authority, or starts a model request.
- Give consumed input one interaction owner. Preserve the target selected when an operation begins; navigation and late results cannot redirect it.
- Late replies must match the request, Session, directory, and editor revision that issued them. They cannot replace newer state or clear a newer failure.
- Leaving a view neither cancels work nor creates a retry policy. Background updates never reorder rows under the pointer or change action targets.

Explicit effects:

- Require explicit acceptance for sending, capture, configuration, and execution controls. Show the target, effect, pending state, and supported recovery.
- Pause, Resume, Stop, and Compact execute directly; Close confirms because it ends the Session. Settings and preferences change only on Apply.
- Distinguish admission, execution, retained content, and model-context inclusion. A receipt, process exit, answered question, or completed child report does not establish task success.
- Report unknown effects, failed saves, and failed copies honestly. A failed operation never falls back to partial or different content.

Drafts and recovery:

- Preserve local drafts and reading positions through navigation, refresh, resize, and shared Session updates. Invalidate a source selection only when its source changes or disappears.
- Submission clears only the draft revision it sent. Rejection or uncertainty restores it only while that editor is untouched; otherwise offer separate recovery that keeps both drafts.
- Unsent references, unresolved recoveries, and unconfirmed history changes prevent guarded keyboard exit; **Quit** (`Ctrl+P`) remains available.

Content and sources:

- Keep literal content separate from decoration. Copy source whitespace, punctuation, and newlines; never copy soft wraps or substitute current files for retained evidence.
- Identify incomplete content: folded, paged, truncated, or unavailable sources say so, and unknown totals stay unknown. Disclosure, loading, and copying never rerun work.
- Show unresolved failures and required actions before routine progress. Update progress in place without invented percentages; missing values are unavailable, never zero.
- Follow new output only at the bottom without a text selection. Reading older output keeps its anchor, and opening a reader always requires an action.

Presentation:

- Labels carry meaning without color, hover, motion, or font. Simple symbols changes only decoration; Color Off keeps labels, emphasis, underline, and reverse selection.
- Measure cells and clip at grapheme boundaries. Wrap prose at language boundaries while keeping code, paths, and diffs literal.
- Tool entries render the host summary generically; the client has one argument and result formatter and never interprets tool names.
- Keyboard and cell-grid tests alone do not establish screen-reader support.

## Local shell commands

`!` runs a client-owned noninteractive command under the local account and environment in the displayed directory.
Its stdin reaches EOF immediately, and `cd` affects only that invocation. Backend and model output cannot launch local commands.
Agent Stop does not stop a local command; Esc interrupts it, and client exit cleans up the command and its descendants.
Sharing with the agent is chosen at launch and delivers one context-only message without waking the model.
Local only keeps the record outside backend history, model context, and logs; it does not hide the command's effects.
[Process requirements](sandbox.md#host-side-adapters) define the supported environment.

## Keys and commands

Bindings are fixed; aliases such as Ctrl+I/Tab and Ctrl+M/Enter have the same action.
Every operation is keyboard-reachable through suggestions or visible controls.
One focused interaction consumes each key. Menus retain focus until dismissal; Tab/Shift+Tab
traverse visible controls/readers and stay within an open menu. Passive status takes no focus.

| key | effect |
|---|---|
| Enter | run the selected omni-palette action, otherwise send a message or execute in Shell mode; apply the focused panel action |
| Alt+Enter, Shift+Enter | insert a newline inside the editor (when the terminal reports the chord) |
| Ctrl+P | toggle the modal omni-palette without changing the composer draft |
| Esc | Dismiss the active interaction first (including the omni-palette or `@` completion), or return focus to the composer. From the composer, interrupt running work without clearing the draft. Leave idle Shell mode. From an empty, idle message composer, press twice to edit a previous prompt. |
| Ctrl+C | Dismiss the omni-palette, `@` completion, a menu, browser, or utility view first. Otherwise, interrupt execution, clear composer text, or exit an empty composer under the rules below. |
| Ctrl+D | Exit from an empty, focused conversation composer with no unsent references or open picker. Otherwise, delete the character at the cursor in a focused editor. |
| Tab, Shift+Tab | move between visible controls and reading areas; stay inside an open menu; Tab attaches the selected candidate during `@` reference completion |
| Up, Down | Select an omni-palette match when open, navigate the focused list or editor, or browse history from an empty composer. |
| Left, Right | Move by a user-perceived character in an editor. Without Shift, collapse a selection to its corresponding edge. |
| Ctrl+Left, Ctrl+Right | move by a word in an editor |
| Shift+arrows | extend the focused editor or reader selection when the terminal reports the chord; never replace text with a recalled input |
| Home, End | reach the current logical editor line boundary; Ctrl+Home/End reach the draft boundary |
| Ctrl+A, Ctrl+E | move to the start or end of the current editor line |
| Ctrl+U, Ctrl+K | remove text before or after the cursor on the current line, with undo |
| Ctrl+W | remove the preceding word, with undo |
| Ctrl+_ | undo the last editor change |
| PageUp, PageDown | move the reading viewport; Space starts or finishes a reader selection |
| Right-click | copy the current pointer selection and clear it after confirmed success |

| composer input | behavior |
|---|---|
| `/` in composer | sent as literal message text (paths such as `/etc/hosts` trigger no command layer) |
| `!` at composer start | enter local Shell mode, preserving both drafts |
| `@` at message start or after whitespace | permitted file completion outside code, paste, and Shell; capture before attaching |
| `Enter` / trailing `\` | `Enter` submits the message; a trailing `\` stays literal text. Use `Shift+Enter` or `Alt+Enter` to insert a newline. |
| bracketed paste | one literal undoable insertion, including `/`, `!`, `@`, and newlines |

Ctrl+C first dismisses the omni-palette, `@` completion, menus, browsers, Settings, or utility readers without
interrupting execution or discarding edits. In the conversation it interrupts the selected agent
or local Shell command. While interruption is pending it cannot clear or exit.
When idle it clears focused composer text with undo, or exits an empty eligible composer.
Ctrl+D exits only from an empty focused conversation composer without open interaction/references;
otherwise it deletes forward. Neither is a copy shortcut. No double-press exit gesture exists.

Up recalls history only from an empty composer or unchanged recalled text with no selection and
cursor at a draft boundary. Down beyond newest restores the empty draft. Editing ends recall.
Message and Shell histories remain separate, and recall never reattaches references.

### Contextual key hints

- Derive hints from the same focus, mode, bindings, and availability as dispatch.
  They describe current actions, including `@` completion, omni-palette navigation, sending, reference acceptance, dismissal,
  and local-shell interruption. Keep them in the supporting row or owning panel, with the full
  list in Help. Omit unavailable hints; the omni-palette retains unavailable actions with reasons.
- Chrome separates a single-row top ribbon (Session identity breadcrumb, problems, history sync progress, Goal badge, child count, working directory, Git branch, host mode) from a full-width composer horizon gauge showing active progress while scrolled, context window percentage, model, active reasoning effort, and charged/budgeted token counts without currency estimates. Routine `Idle` and zero-token states remain silent, and `Answer question` appears in the supporting row when a structured `Question` cannot dock.
- Inspection panels (`Reader`, `Files`, `Changes`, `Call`, `Item`, `Diagnostics`) open as a split right drawer on wide terminals (`>= 108` columns and `>= 10` work rows) and fall back to centered scrim modals on narrower screens; management and action panels (`Sessions`, `Rewind`, `Settings`, `Preferences`, `Model`, `Goal`, `Budget`, `Status`, `Tools`, `Help`, `Notice`, `Close`, `Search`, `References`, `Setup`, `Rename`) open as centered scrim modals. Structured `Question` gates dock below the scrollable conversation transcript when vertical room permits, and `@` `Reference` completion opens as a floating popup anchored above the composer.

### Omni-palette commands

Press `Ctrl+P` to filter and run commands without modifying composer drafts:

| command | action |
|---|---|
| `New session` | start an empty conversation; keep history and running work; choose directory and model before sending |
| `Sessions` | find and switch Sessions in one list |
| `Rename session` | open the title editor for the current Session (nonblank single line, at most 80 text elements) |
| `Workspace` | open the last inspected file or browse workspace files |
| `Files` | browse workspace files |
| `Changes` | open the Changes browser for the current workspace |
| `Status` | inspect current Session, connection, model, and usage details |
| `Answer question` | open the active structured Question panel |
| `Tools and access` | inspect selected tools, available capabilities, activation sources, and access scope |
| `Warnings` | inspect unresolved notices and failures |
| `Search` | search the current conversation |
| `Model` | choose a model and supported reasoning effort |
| `Settings` | edit current-Session settings, defaults, and interface preferences with explicit scope |
| `Copy reply` | copy the latest completed agent reply in the current Session |
| `Shell` / `Message` | switch between local Shell mode and agent messages |
| `Pause` / `Resume` / `Stop` | pause starting new agent work, resume paused work, or cancel execution |
| `Close session` | end this Session after confirmation |
| `Goal` | inspect the objective, decision, and observations; explicitly edit, resume, or clear continued work |
| `Budget` | set the Session token budget |
| `Edit previous prompt` | choose a previous prompt, rewind before its turn, and restore it for editing |
| `Fork conversation` | create and select a new Session from the current conversation |
| `Compact context` | request context compaction directly |
| `Help` | show shortcuts and basic interaction guidance |
| `Quit agent` | shut down the connected host and all its Sessions |
| `Quit` | exit standalone mode and stop its Runtime, or close an attached TUI without stopping the shared host |

Goal reactivation remains separate from Session resume. Backend rules remain authoritative after
selection, including controls for idle Sessions. Read-only Status and Warnings remain usable offline.
**New session** does not erase scrollback, cancel execution, or request a model.
**Copy reply** copies committed agent Markdown without reasoning, tool output, or decoration, and reports
absent, unfinished, or failed output without claiming success.
Composer text starting with `/` submits as an ordinary literal message; `!<command>` is local Shell input, not an omni-palette action or model tool.
