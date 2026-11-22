# Terminal client

This document defines interaction principles and controls.
[Client architecture](../src/Galatea.App/Tui/README.md) owns state and rendering;
[Client protocol](client.md) owns operation fields;
[Client acceptance](testing.md#client-acceptance) owns component regression cases and real-terminal journeys.
[Status](status.md#client) records implementation and acceptance gaps.
Use [README](../README.md) to launch and [keys and commands](#keys-and-commands) for controls.

The terminal client attaches to the background host. **Quit** (`Ctrl+P`) leaves it running; when Sessions are running, Quit first asks whether to keep their work running in the background or stop it.
**Quit agent** (`Ctrl+P`) stops the host and all its Sessions. Several windows can attach to one host; they share the conversation, and each window owns its drafts, selection, and reading position.

## Scope

The required workflow is compose, send, inspect progress and retained evidence, control work, and recover.
Preserve drafts, request identities, explicit targets, and source completeness.
Keyboard access, selectable conversation text, copyable diagnostics, and native clipboard access are baseline.

Path input and source inspection are baseline. The client has no file browser or diff viewer; the agent's tools and the user's editor cover those.
Arbitrary selection in every panel, folded paste, timing-based paste detection, custom palettes, and OSC 52 are optional.
Qualify each claimed operating system, terminal, and assistive technology combination separately.

## Interaction principles

Independence and ownership:

- Keep editing, reading, and execution independent. Inspection never submits work, changes authority, or starts a model request.
- Give consumed input one interaction owner. Preserve the target selected when an operation begins; navigation and late results cannot redirect it.
- Late replies must match the request, Session, directory, and editor revision that issued them. They cannot replace newer state or clear a newer failure.
- Leaving a view neither cancels work nor creates a retry policy. Background updates never reorder rows under the pointer or change action targets.

Explicit effects:

- Require explicit acceptance for sending, configuration, and execution controls. Show the target, effect, pending state, and supported recovery.
- Stop and Compact execute directly; Close confirms because it ends the Session. Settings applies cyclic options (`Left`/`Right`) immediately and commits inline text edits directly on `Enter`.
- Distinguish admission, execution, retained content, and model-context inclusion. A receipt, process exit, answered question, or completed child report does not establish task success.
- Report unknown effects, failed saves, and failed copies honestly, and surface live action confirmations (`✓`) and errors (`!`) both in the supporting footer and inline in open panel headers without shifting control positions. A failed operation never falls back to partial or different content.

Drafts and recovery:

- Preserve local drafts and reading positions through navigation, refresh, resize, and shared Session updates. Invalidate a source selection only when its source changes or disappears.
- Submission clears the draft revision it sent. A refusal or uncertain admission restores the prompt if the composer is empty. If newer typing occupies the composer, Alerts offers the earlier prompt for copying or restoring to an empty composer.
- Unresolved recoveries and unconfirmed history changes prevent guarded keyboard exit; **Quit** (`Ctrl+P`) remains available.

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
| Enter | run the selected `/` or omni-palette command, otherwise send a message or execute in Shell mode; commit an inline setting or confirm a panel action |
| Alt+Enter, Shift+Enter | insert a newline inside the editor (when the terminal reports the chord) |
| `/` at composer start | open the dual-pane command menu inline above the composer (`Ctrl+P` also toggles the omni-palette while keeping a non-slash draft) |
| Esc, Ctrl+C | Inside menus, clear a focused non-empty filter, cancel an inline edit, or step back to the covered panel or conversation. In the composer, `Esc` clears a bare `/` command prefix, dismisses `/query` completion while keeping literal text, interrupts the current model step or local Shell command without clearing the draft, leaves idle Shell mode, or (pressed twice when empty and idle) edits a previous prompt; `Ctrl+C` interrupts execution, clears composer text, or exits an empty eligible composer. |
| Ctrl+D | Leave from an empty, focused conversation composer with no open picker, asking first when Sessions are running. Otherwise, delete the character at the cursor in a focused editor. |
| Tab, Shift+Tab | autocomplete the selected `/` command or insert the selected `@` path; move between visible controls and reading areas |
| Up, Down | Select a `/` or omni-palette command when open; inside menus, navigate list items or move vertically between rows (tabs, filter, list, editor, and action buttons); browse history from an empty composer. |
| Left, Right | Switch submenu tabs directly when focused on the tab bar (`Status · Config`), open the focused Session on `Right` in the `Sessions` list, cycle and apply option values in Config, move between buttons on an action row, or move by a character in an editor. |
| Alt+Left, Alt+Right (`Alt+[`, `Alt+]`) | Switch between deck tabs (`Status · Config`) from any Inspector control. In the path picker, go Back or Forward in folder history. |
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
| `@` at message start or after whitespace | complete a path in the conversation's working directory, outside code, paste, and Shell; the chosen path is inserted as `@path ` text, and the agent reads it with its own tools |
| `Enter` / trailing `\` | `Enter` submits the message; a trailing `\` stays literal text. Use `Shift+Enter` or `Alt+Enter` to insert a newline. |
| bracketed paste | one literal undoable insertion, including `/`, `!`, `@`, and newlines |

In Sessions, Search, Tools, and Config, Ctrl+C and Esc clear a focused non-empty filter first. The next press steps back if the filter is empty. Inside an inline settings editor, either key cancels the edit. In the composer, Ctrl+C interrupts the current model step or local Shell command. While interruption is pending it cannot clear or exit.
When idle it clears focused composer text with undo, or exits an empty eligible composer.
Ctrl+D exits only from an empty focused conversation composer without an open interaction;
otherwise it deletes forward. Neither is a copy shortcut. No double-press exit gesture exists.

Up recalls history only from an empty composer or unchanged recalled text with no selection and
cursor at a draft boundary. Down beyond newest restores the empty draft. Editing ends recall.
Message and Shell histories remain separate.

### Contextual key hints

- Derive hints from the same focus, mode, bindings, and availability as dispatch.
  They describe current actions, including `/` command discovery, `@` completion, sending, path insertion, dismissal,
  and local-shell interruption. Keep them in the supporting row or owning panel, with the full
  list in Help. Omit unavailable hints; the `Ctrl+P` command palette retains unavailable actions with reasons while `/` omits them.
- Chrome separates a borderless single-row top header (`◇` emblem, Session identity breadcrumb, problems, history sync progress, waiting, closed, or read-only badge, active subagent count, working directory, Git branch, host mode, and `!N` attention count) from a full-width composer horizon gauge showing active progress while scrolled, a segmented context bar whose full width is the point where automatic compaction runs, context percentage, model, active reasoning effort, and charged/budgeted token counts without currency estimates. Routine `Idle` and zero-token states remain silent, and `Answer question` appears in the supporting row when a structured `Question` cannot dock.
- Question, Rewind, Rename, and Close dock below the transcript so the conversation stays visible. Question approvals require a focused choice and Enter. Rewind highlights the selected prompt, dims later turns, and offers **Fork before prompt**.
- Inspector, Tools, Model, path pickers, and browsers open as bottom drawers and replace the composer. Most drawers fit their content up to the available pane height. A full-width rule separates the drawer from any transcript rows above it. Focus traversal and pointer input stay in the drawer while it is open. Covering a panel preserves its filters and focus. A dismissed browser starts fresh when reopened.
- **Status** opens on the active tab. Use Left and Right to switch tabs and Down to reach status actions. **Config** opens on **Filter**. Use Up to reach the tabs and Down to enter the settings list. Up from the first setting returns to Filter. Alt+Left and Alt+Right switch tabs from anywhere in the Inspector.
- **Config** groups **Session**, **Global**, and **Avatar** settings. Filter searches visible rows by group, label, key, displayed value, and description. Use Left and Right to apply choices, or Enter to edit a text field or browse for a path. Escape cancels an edit, clears the filter, or closes the drawer. See [configuration scopes](configuration.md#terminal-client-preferences) and [Avatar setup](avatar.md).
- **Allowed tools** opens a checklist. Enter or Space toggles the highlighted tool for the current Session. **Search tools…** filters loaded names, and Enter in that field searches the host catalog. Use **More capabilities** to load another page. Escape clears a nonempty search first, then returns to the originating row or closes the drawer.
- **Select model** opens on the model list. Use Up and Down to choose a model, Left and Right to set effort, and Enter to apply both to the current Session or draft. **Custom model…** opens a model ID editor. Ctrl+S saves the selected model and effort to `config.json` for future Sessions after the host restarts.
- The horizon shows the root's spend whenever it shows a shared token limit. Status labels child charges and root charges separately.
- Galatea uses the terminal's native background and selects foreground colors from the reported background. It uses ANSI 16 colors when the terminal does not report a background. On wide screens the Live Rack shows child Sessions beside the conversation.
- The `@` and `/` pickers open above the composer. Dismissing `@` completion or choosing a path restores any gate it covered.

### Settings path picker

Press Enter on a path row in Config to browse the local filesystem. The picker starts at the saved folder or the parent of the saved file. The Motion picker can start beside the Avatar model. The remaining fallbacks are the conversation's working directory and your home folder.
The picker reserves the available drawer height so loading, filtering, and changes in selection keep the navigation controls anchored.

| action | keyboard and mouse |
|---|---|
| Navigate the tree | Up and Down move between rows. Left and Right collapse and expand a folder inline. Space toggles expansion. Click a row to highlight it, then click **Expand** or **Collapse**. |
| Open a folder or choose a file | Press Enter on the row, or click **Open folder** or **Choose file**. |
| Go Back or Forward | Press Alt+Left or Alt+Right, or use **Back** and **Forward**. Opening a different folder after going Back replaces the forward history. |
| Go to the parent or home folder | Use Backspace in the tree or click **Parent**. Use Alt+Home or click **Home** for your home folder. |
| Filter or jump | Type in **Filter / Path** to match visible names, or paste an absolute path or `~/...` and press Enter to open a folder or choose a file. |
| Choose a folder or clear a field | Use **Select this folder** for the open folder. Use **Clear** for optional paths, or **Authored (PMX physics)** for authored Avatar motion. |

Folder pickers show files marked with `·` as previews. **Filter / Path** matches both file and folder names.
File pickers show matching extensions by default. **All files** (Alt+A) reveals other files. File selection still checks the field's extensions. **Show dotfiles** (Alt+H) reveals hidden entries, as does a filter starting with `.`. Large listings show a truncation message. Browsing only reads local filesystem metadata. Confirming or pressing Esc returns to the originating row.

### Slash and omni-palette commands

Type `/` at the start of the composer (or press `Ctrl+P` to keep an existing draft) to filter and run commands:

| command | action |
|---|---|
| `New session` | start an empty conversation in the launch directory; keep history and running work; choose the model before sending |
| `Sessions` | find and switch Sessions in one list |
| `Rename session` | open the title editor for the current Session (nonblank single line, at most 80 text elements) |
| `Status` | inspect current Session, connection, model, and usage details |
| `Answer question` | open the active structured Question panel |
| `Tools` (`access`) | open the checklist of host tools allowed for the current Session |
| `Warnings` (`alerts`) | inspect unresolved notices and failures |
| `Search` | search the current conversation |
| `Model` | open the model and reasoning effort picker |
| `Avatar` | focus **Avatar · Model** in Config, including while disconnected |
| `Settings` (`config`) | filter and edit Session, Global, and Avatar settings |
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
| `Quit` | leave the client; the host keeps running, and running work stays or stops as chosen in the prompt |

A retained-text copy completes for its originating item even after switching Sessions. Reconnecting refreshes metadata against the connected host instance. Backend rules remain authoritative after selection, including controls for idle Sessions and Sessions another host runs. Read-only Status and Warnings remain usable offline.
**New session** does not erase scrollback, cancel execution, or request a model.
**Copy reply** copies committed agent Markdown without reasoning, tool output, or decoration, and reports
absent, unfinished, or failed output without claiming success.
Composer text starting with `/` submits as an ordinary literal message; `!<command>` is local Shell input, not an omni-palette action or model tool.
