# Terminal client

This document defines interaction principles and controls.
[Client architecture](../src/Galatea.App/Tui/README.md) owns state and rendering;
[Client protocol](client.md) owns operation fields;
[Client acceptance](testing.md#client-acceptance) owns component regression cases and real-terminal journeys.
[Status](status.md#client) records implementation and acceptance gaps.
Use [README](../README.md) to launch and [keys and commands](#keys-and-commands) for controls.

The terminal client attaches to the background host. Use `/exit` to leave. While work is running, choose **Leave running** to come back later with `galatea attach`. **Stop tasks & exit** requests host shutdown and closes the window after the host confirms the request. Other attached windows lose their connection.
Run `/stop-host` to stop the host and all its Sessions. Several windows can attach to one host. They share the conversation, and each window owns its drafts, selection, and reading position.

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
- Unresolved recoveries and unconfirmed history changes prevent guarded keyboard exit; `/exit` remains available.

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

Type `!` at the start of the composer to enter Shell mode. Commands run under your local account in the displayed folder without interactive input.
Press Esc to return to chat when no command is running. Backspace also returns to chat when the shell draft is empty. Both drafts stay available.
Its stdin reaches EOF immediately, and `cd` affects only that invocation. Backend and model output cannot launch local commands.
Agent Stop does not stop a local command; Esc interrupts it, and client exit cleans up the command and its descendants.
Use **Share output** to choose whether the agent can see the result. Galatea uses the setting when you launch the command. Shared output becomes part of the chat without starting a reply.
With sharing off, output stays in this window. The command still affects the local system.
[Process lifetime](execution.md#subprocess-lifetime) define the supported environment.

## Keys and commands

Bindings are fixed; aliases such as Ctrl+I/Tab and Ctrl+M/Enter have the same action.
Every operation is keyboard-reachable through suggestions or visible controls.
One focused interaction consumes each key. Menus retain focus until dismissal; Tab/Shift+Tab
traverse visible controls/readers and stay within an open menu. Passive status takes no focus.

| key | effect |
|---|---|
| Enter | run the selected `/` or omni-palette command, otherwise send a message or execute in Shell mode; commit an inline setting or confirm a panel action |
| Alt+Enter, Shift+Enter | insert a newline inside the editor (when the terminal reports the chord) |
| `/` at composer start | open the command menu inline above the composer |
| Ctrl+P | Open the command menu and keep the draft. |
| `?` in empty chat input | Open the **Shortcuts** drawer. |
| Ctrl+R | Search previous prompts from the composer. |
| Shift+Tab | Cycle the current Session's permission mode from the composer or conversation. Move to the previous control while a drawer, gate, or palette is open. |
| Alt+P | Open the model and reasoning effort picker. |
| Alt+V | Hide or show the UI over an active avatar. The idle composer shows **Alt+V Hide UI** when space permits. |
| Shift+M | Cycle avatar display modes while the UI is hidden. |
| Esc, Ctrl+C | Inside menus, clear a focused non-empty filter, cancel an inline edit, or step back to the covered panel or conversation. In the composer, `Esc` clears a bare `/` command prefix, dismisses `/query` completion while keeping literal text, interrupts the current model step or local Shell command without clearing the draft, leaves idle Shell mode, or (pressed twice when empty and idle) edits a previous prompt; `Ctrl+C` interrupts execution, clears composer text, or exits an empty eligible composer. |
| Ctrl+D | Leave from an empty, focused conversation composer with no open picker, asking first when Sessions are running. Otherwise, delete the character at the cursor in a focused editor. |
| Tab | Complete the selected `/` command, insert the selected `@` path, or move to the next visible control. |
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
| `!` at composer start | enter Shell mode and keep both drafts |
| `?` in empty chat input with no drawer or menu open | show **Shortcuts** |
| `@` at message start or after whitespace | complete a path in the conversation's working directory, outside code, paste, and Shell; the chosen path is inserted as `@path ` text, and the agent reads it with its own tools |
| `Enter` / trailing `\` | `Enter` submits the message; a trailing `\` stays literal text. Use `Shift+Enter` or `Alt+Enter` to insert a newline. |
| bracketed paste | one literal undoable insertion, including `/`, `!`, `@`, `?`, and newlines |

In Sessions, Search, Tools, and Config, Ctrl+C and Esc clear a focused non-empty filter first. The next press steps back if the filter is empty. Inside an inline settings editor, either key cancels the edit. In the composer, Ctrl+C interrupts the current model step or local Shell command. While interruption is pending it cannot clear or exit.
When idle it clears focused composer text with undo, or exits an empty eligible composer.
Ctrl+D exits only from an empty focused conversation composer without an open interaction;
otherwise it deletes forward. Neither is a copy shortcut. No double-press exit gesture exists.

Up recalls history only from an empty composer or unchanged recalled text with no selection and
cursor at a draft boundary. Down beyond newest restores the empty draft. Editing ends recall.
Message and Shell histories remain separate.

Press Ctrl+R to open **Filter history…** with the search field focused. The drawer lists distinct prompts from the current input mode, newest first. Type to filter, then use Up and Down from either the filter or the list. Enter fills the composer for editing and closes the drawer. Esc clears the filter first. Esc on an empty filter returns to the existing draft.

### Avatar overlay

The [avatar](avatar.md#interaction) fills the terminal behind the Agent UI at 20 columns by 8 rows or larger.
Drag or scroll in the center of the empty landing screen to move the camera.
Press `Alt+V` to hide the UI while keeping the current draft and conversation.
A one-row hint lists the camera controls.
While the UI is hidden, `Esc` restores it before any other dismissal or interrupt.
Typing or pasting restores the composer. Space pauses or resumes animation, `+` and `-` zoom, and `Shift+M` cycles the display.

### Contextual key hints

- Derive hints from the same focus, mode, bindings, and availability as dispatch.
  They describe current actions, including `/` command discovery, `@` completion, sending, path insertion, dismissal,
  and local-shell interruption. Keep them in the supporting row or owning panel. Press `?` on empty chat input for the common bindings. Both command menus explain unavailable actions in the description column.
- The conversation starts at the top edge. The horizon above the composer shows the model, reasoning effort, context percentage, and token spend or budget when available. It also shows connection and Session badges, active subagent count, and a compact title as space permits. Select `!N` at the right to open attention items. Routine idle and unbudgeted zero-token states stay silent.
- The supporting row below the composer gives required actions and notices priority. An idle composer shows the permission mode, workspace folder, Git branch, and shortcuts as space permits. A draft shows **Enter Send** and applicable mode or interruption hints. **Answer question** appears when a structured Question cannot dock.
- Question, Rewind, Rename, and Close dock below the transcript so the conversation stays visible. Question approvals require a focused choice and Enter. Rewind highlights the selected prompt, dims later turns, and offers **Fork before prompt**.
- Inspector, Tools, Model, path pickers, and browsers open as bottom drawers and replace the composer. Most drawers fit their content up to the available pane height. A full-width rule separates the drawer from any transcript rows above it. Focus traversal and pointer input stay in the drawer while it is open. Covering a panel preserves its filters and focus. A dismissed browser starts fresh when reopened.
- **Status** opens on its tab. **Config** opens directly on **Filter**. Switching tabs with Left, Right, or Alt+Arrow focuses the newly active tab. From the Config tab, press Down to reach Filter and Down again to enter the settings list. Up from the first setting returns to Filter.
- **Config** groups **Session**, **Global**, and **Avatar** settings. Filter searches visible rows by group, label, key, displayed value, and description. Use Left and Right to cycle choices. On **Provider** and **Display**, Enter, Space, or a click also applies the next choice. Activating other rows opens the corresponding editor or picker. Escape cancels an edit, clears the filter, or closes the drawer. See [configuration scopes](configuration.md#terminal-client-preferences) and [Avatar setup](avatar.md).
- **Avatar** shows **Model**, with **Display** available once a PMX is configured. The client saves these fields as `model` and `display` in `tui.json`. The worker applies the PMX's authored secondary physics automatically.
- **Allowed tools** opens a checklist. Enter or Space toggles the highlighted tool for the current Session. **Search tools…** filters loaded names, and Enter in that field searches the host catalog. Use **Load more** to see more tools. Escape clears a nonempty search first, then returns to the originating row or closes the drawer.
- **Select model** opens on the model list. Use Up and Down to choose a model and Left and Right to set effort. Enter applies the selection to the current chat and saves it as the default when a versioned settings snapshot is available and no save is pending. **Custom model…** opens a model ID editor with the same Enter action. Drafts can change model and effort while offline.
- **Resume chat** opens on **Search…**. Type to filter loaded chats by title, excerpt, ID, or working directory. Enter in Search queries the host. Enter on a row opens the chat. Use **Show children**, **View alert**, or **Load more** when available. **Follow up in parent** is available when browsing from a closed child Session.
- **Status** shows Session identity, directory and Git branch, connection, model and reasoning effort, and context usage. It includes the provider, endpoint, and credential reference when settings are available. Active work, alerts, and token charges appear when relevant. Status labels child and root charges separately. Use **Open parent** in a child Session or **Reconnect** when disconnected.
- Select text in Alerts to copy it. Use `/copy` to copy the last completed reply or use the copy action on a code block.
- Galatea uses the terminal's native background and selects foreground colors from the reported background. It uses ANSI 16 colors when the terminal does not report a background. On wide screens the Live Rack shows child Sessions beside the conversation.
- The `@` and `/` pickers open above the composer. Dismissing `@` completion or choosing a path restores any gate it covered.

### Settings path picker

Run `/cd` from the composer or press Enter on a path row in Config to browse the local filesystem. The picker starts at the saved folder or the parent of the saved file. The fallbacks are the conversation's working directory and your home folder.
The picker reserves the available drawer height and uses one action bar. Its controls stay in place through loading, errors, and changes in the tree. Compact windows use shorter button labels.

| action | keyboard and mouse |
|---|---|
| Navigate the tree | Up and Down move between rows. Left and Right collapse and expand a folder inline. Space toggles expansion. |
| Open a folder or choose a file | Press Enter on the row or click it. |
| Go Back or Forward | Press Alt+Left or Alt+Right. Opening a different folder after going Back replaces the forward history. |
| Go to the parent or home folder | Activate the top `../` row or press Backspace anywhere in the tree. Use Alt+Home or click **Home** for your home folder. |
| Filter or jump | Type in **Filter / Path** to match visible names, or paste an absolute path or `~/...` and press Enter to open a folder or choose a file. |
| Choose a folder or clear a field | Use **Select this folder** for the open folder. Use **Clear** for optional paths. Clearing Avatar **Model** disables the avatar. |

With an empty name filter, the tree shows `../` whenever a parent exists. A newly opened folder selects the first real entry unless there is a saved highlight. An empty folder selects `../`.
Folder pickers show files marked with `·` as previews. **Filter / Path** matches both file and folder names.
File pickers show matching extensions by default. **All files** (Alt+A) reveals other files. File selection still checks the field's extensions. **Show dotfiles** (Alt+H) reveals hidden entries, as does a filter starting with `.`. Large listings show a truncation message. Browsing only reads local filesystem metadata. Confirming or pressing Esc returns to the composer or originating Config row.

### Slash and omni-palette commands

Type `/` at the start of the composer or press Ctrl+P to keep an existing draft.
Each row shows the command name and a one-line description. An unavailable command shows its reason in the description column. The root lists these commands in order.

| command | action |
|---|---|
| `/clear` (`/new`) | Start a new chat in the launch directory. |
| `/resume` (`/sessions`) | Resume a previous chat. |
| `/model` | Switch model and reasoning effort. |
| `/config` (`/settings`) | Edit settings. |
| `/tools` (`/permissions`, `/access`) | Manage allowed tools. |
| `/avatar` | Configure the 3D character. |
| `/status` | Show Session, connection, model, and usage details. |
| `/compact` | Summarize the chat to free context. |
| `/rewind` | Jump back to an earlier prompt. |
| `/cd` | Open the working directory picker. |
| `/copy` | Copy the last completed reply. |
| `/search` | Find text in this chat. |
| `/exit` (`/quit`) | Exit Galatea. Choose whether running work continues when prompted. |

Search for `rename`, `fork`, `warnings`, `stop`, `close`, `help`, `stop-host`, or `answer` for additional actions. The active avatar adds **Hide UI** or **Show UI**. Search for **Avatar: Display** to open the display setting.
Shift+Tab or `permission-mode` advances an existing Session through default, accept edits, plan, and auto. Bypass requires explicit configuration.

A retained-text copy completes for its originating item even after switching Sessions. Reconnecting refreshes metadata against the connected host instance. Backend rules remain authoritative after selection, including controls for idle Sessions and Sessions another host runs. Read-only Status and Warnings remain usable offline.
`/clear` preserves previous chats and running work.
`/copy` copies committed agent Markdown without reasoning, tool output, or decoration, and reports
absent, unfinished, or failed output without claiming success.
Esc dismisses slash completion and keeps a nonempty query as literal draft text. A leading `!` opens local Shell input.
