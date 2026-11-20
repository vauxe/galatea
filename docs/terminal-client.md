# Terminal client

This document defines interaction principles and controls.
[Client architecture](../src/Galatea.App/Tui/README.md) owns state and rendering;
[Client protocol](client.md) owns operation fields;
[Client acceptance](testing.md#client-acceptance) owns component regression cases and real-terminal journeys.
[Status](status.md#client) records implementation and acceptance gaps.
Use [README](../README.md) to launch and [keys and commands](#keys-and-commands) for controls.

Standalone launch owns its host; **Quit** (`Ctrl+P`) stops it. Closing an attached client leaves its shared host running.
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
- Stop and Compact execute directly; Close confirms because it ends the Session. Settings applies cyclic options (`Left`/`Right`) immediately and commits inline text edits directly on `Enter`.
- Distinguish admission, execution, retained content, and model-context inclusion. A receipt, process exit, answered question, or completed child report does not establish task success.
- Report unknown effects, failed saves, and failed copies honestly, and surface live action confirmations (`✓`) and errors (`!`) both in the supporting footer and inline in open panel headers without shifting control positions. A failed operation never falls back to partial or different content.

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

- Labels carry meaning without hover, motion, or custom fonts, pairing semantic foreground colors with bold, dim, underline, and reverse-video cues on the native terminal background.
- Measure cells and clip at grapheme boundaries. Wrap prose at language boundaries while keeping code, paths, and diffs literal.
- Tool entries render the host summary generically; the client has one argument and result formatter and never interprets tool names.
- Keyboard and cell-grid tests alone do not establish screen-reader support.

## Local shell commands

`!` runs a client-owned noninteractive command under the local account and environment in the displayed directory.
Its stdin reaches EOF immediately, and `cd` affects only that invocation. Backend and model output cannot launch local commands.
Agent Stop does not stop a local command; Esc interrupts it, and client exit cleans up the command and its descendants.
Sharing with the agent is chosen at launch and delivers one context-only message without waking the model.
Local only keeps the record outside backend history, model context, and logs; it does not hide the command's effects.
[Process requirements](execution.md#process-owner) define the supported environment.

## Keys and commands

Bindings are fixed; aliases such as Ctrl+I/Tab and Ctrl+M/Enter have the same action.
Every operation is keyboard-reachable through suggestions or visible controls.
One focused interaction consumes each key. Menus retain focus until dismissal; Tab/Shift+Tab
traverse visible controls/readers and stay within an open menu. Passive status takes no focus.

| key | effect |
|---|---|
| Enter | run the selected `/` or omni-palette command, otherwise send a message or execute in Shell mode; confirm and save staged option values or panel actions |
| Alt+Enter, Shift+Enter | insert a newline inside the editor (when the terminal reports the chord) |
| `/` at composer start | open the dual-pane command menu inline above the composer (`Ctrl+P` also toggles the omni-palette while keeping a non-slash draft) |
| Esc, Ctrl+C | Inside menus, cancel an uncommitted field edit, staged option, or focused non-empty filter, or step back one menu level (returning to the composer from a top-level panel). In the composer, `Esc` clears a bare `/` command prefix, dismisses `/query` completion while keeping literal text, interrupts running work without clearing the draft, leaves idle Shell mode, or (pressed twice when empty and idle) edits a previous prompt; `Ctrl+C` interrupts execution, clears composer text, or exits an empty eligible composer. |
| Ctrl+D | Exit from an empty, focused conversation composer with no unsent references or open picker. Otherwise, delete the character at the cursor in a focused editor. |
| Tab, Shift+Tab | autocomplete the selected `/` command or attach the selected `@` candidate; move between visible controls and reading areas |
| Up, Down | Select a `/` or omni-palette command when open; inside menus, navigate list items or move vertically between rows (tabs, filter, list, editor, and action buttons); browse history from an empty composer. |
| Left, Right | Switch submenu tabs directly when focused on the tab bar (`Status · Config · Tools · Budget`), open the focused Session on `Right` in the `Sessions` list, cycle and apply option values (`Config` `Provider`/`Model`/`Reasoning`) directly in place, move between buttons on an action row, or move by a character in an editor. |
| Alt+Left, Alt+Right (`Alt+[`, `Alt+]`) | Switch between deck tabs (`Status · Config · Tools · Budget` or `Files · Changes`) from any control inside the panel without moving focus to the top tab bar. |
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
| `/` at composer start | open the command menu inline; paths containing a second `/` (such as `/etc/hosts`) remain literal message text |
| `!` at composer start | enter local Shell mode, preserving both drafts |
| `@` at message start or after whitespace | permitted file completion outside code, paste, and Shell; capture before attaching |
| `Enter` / trailing `\` | `Enter` submits the message; a trailing `\` stays literal text. Use `Shift+Enter` or `Alt+Enter` to insert a newline. |
| bracketed paste | one literal undoable insertion, including `/`, `!`, `@`, and newlines |

Ctrl+C and Esc inside any menu cancel an uncommitted field edit, staged option, or focused non-empty filter, or step back one menu level (returning to the conversation from a top-level panel)
without interrupting execution or discarding composer drafts. In the conversation, Ctrl+C interrupts the selected agent
or local Shell command. While interruption is pending it cannot clear or exit.
When idle it clears focused composer text with undo, or exits an empty eligible composer.
Ctrl+D exits only from an empty focused conversation composer without open interaction/references;
otherwise it deletes forward. Neither is a copy shortcut. No double-press exit gesture exists.

Up recalls history only from an empty composer or unchanged recalled text with no selection and
cursor at a draft boundary. Down beyond newest restores the empty draft. Editing ends recall.
Message and Shell histories remain separate, and recall never reattaches references.

### Contextual key hints

- Derive hints from the same focus, mode, bindings, and availability as dispatch.
  They describe current actions, including `/` command discovery, `@` completion, sending, reference acceptance, dismissal,
  and local-shell interruption. Keep them in the supporting row or owning panel, with the full
  list in Help. Omit unavailable hints; the `Ctrl+P` command palette retains unavailable actions with reasons while `/` omits them.
- Chrome separates a borderless single-row top header (`◇` emblem, Session identity breadcrumb, problems, history sync progress, waiting, closed, or read-only badge, active subagent count, working directory, Git branch, host mode, and `!N` attention count) from a full-width composer horizon gauge showing active progress while scrolled, a segmented context bar whose full width is the point where automatic compaction runs, context percentage, model, active reasoning effort, and charged/budgeted token counts without currency estimates. Routine `Idle` and zero-token states remain silent, and `Answer question` appears in the supporting row when a structured `Question` cannot dock.
- No panel uses a centered scrim modal. Structured `Question`, `Rewind`, `Rename`, and `Close` actions dock inline below the visible conversation transcript (`DockedGate`), keeping timeline context readable; user-mode tool approvals display an `Approval required` interlock rejecting bare single-digit shortcuts while confirming via `Up`/`Down` + `Enter`, and `Rewind` highlights the selected prompt, dims subsequent turns, warns that workspace files are not reverted, and offers `Fork before prompt` directly below the list (`Down` + `Enter`). Workspace source and diff views (`Reader`, `Files`, `Changes`, `References`) open in a right sliding drawer on wide terminals (`>= 108` columns and `>= 10` work rows) and expand into a full-height sheet beneath the top header on narrower screens. All control, status, and search menus (`Status`, `Settings`/`Config`, `Tools`, `Goal`, `Budget`, `Model`, `Setup`, `Help`, `Notice`, `Sessions`, `Search`, `Call`, `Item`, `Diagnostics`) open in one unified `74`-column centered sheet (`BottomSheet`) beneath the top header, replacing the conversation splash/composer and footer cleanly without unreachable controls below, with keys aligned on the left and values right-aligned in semantic colors across both read-only tables and interactive lists. `Config` presents all `Session` and `Global` settings on one flat filterable list with full-width titled rounded input boxes (`Filter` and inline field editors), a live contextual description of the focused option, and no extra batch-save buttons: `Up`/`Down` move vertically between rows, `Left`/`Right` switch submenu tabs (`Status · Config · Tools · Goal`) or cycle and immediately apply option values (`Provider`/`Model`/`Reasoning`), `Enter` opens a bordered inline input box beneath the visible list (and `Enter` inside the box saves directly), and `Esc`/`Ctrl+C` cancel uncommitted inline edits or step back one level. Galatea always reuses the native terminal background across all surfaces out of the box, selecting vivid dark or light RGB foregrounds when `OSC 11` reports a background and named ANSI 16 semantic foregrounds when `OSC 11` is absent. On wide screens (`>= 116` columns) when no drawer or sheet is open and active `Goal`, `@file` reference digests, or child Sessions exist, a borderless right Live Rack surfaces them alongside the `74`-column prose lane; `@` `Reference` completion and `/` command completion (filtering out unavailable commands) open as centered popups anchored above the composer (`>= 76` columns showing dual-pane live preview).

### Slash and omni-palette commands

Type `/` at the start of the composer (or press `Ctrl+P` to keep an existing draft) to filter and run commands:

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
| `Tools` (`access`) | inspect selected tools, available capabilities, activation sources, and access scope |
| `Warnings` (`alerts`) | inspect unresolved notices and failures |
| `Search` | search the current conversation |
| `Model` | choose and filter a model and supported reasoning effort |
| `Settings` (`config`) | filter, cycle (`Left`/`Right`), and edit `Session` (including token budget) and `Global` (including provider, credentials, and endpoint) settings on one flat screen |
| `Copy reply` | copy the latest completed agent reply in the current Session |
| `Shell` / `Message` | switch between local Shell mode and agent messages |
| `Stop` | interrupt the current model step; background tasks continue |
| `Close session` | end this Session after confirmation |
| `Edit previous prompt` | choose a previous prompt, rewind before its turn, and restore it for editing |
| `Fork conversation` | create and select a new Session from the current conversation |
| `Compact context` | request context compaction directly |
| `Permission mode` | switch the Session to the next mode: default, accept edits, plan, auto; bypass is only set by configuration. A mode other than default stays visible in the horizon. Shift+Tab moves focus in this client, so mode switching is a command |
| `Help` | show shortcuts and basic interaction guidance |
| `Quit agent` | shut down the connected host and all its Sessions |
| `Quit` | exit standalone mode and stop its host, or close an attached client without stopping the shared host |

Backend rules remain authoritative after selection, including controls for idle Sessions and Sessions another host runs. Read-only Status and Warnings remain usable offline.
**New session** does not erase scrollback, cancel execution, or request a model.
**Copy reply** copies committed agent Markdown without reasoning, tool output, or decoration, and reports
absent, unfinished, or failed output without claiming success.
Composer text starting with `/` submits as an ordinary literal message; `!<command>` is local Shell input, not an omni-palette action or model tool.
