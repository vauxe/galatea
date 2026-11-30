# Terminal client

This guide covers how to use Galatea's terminal interface, its key bindings, panels, and local commands.

For related details, see [Client protocol](client.md) for wire messages, [TUI architecture](tui-architecture.md) for state and rendering, [Client acceptance](testing.md#client-acceptance) for test requirements, and [Implementation status](status.md#client) for known gaps.

The terminal client attaches to the shared background host. Use `/exit` to leave: if work is running, choose **Leave running** to detach and return later via `galatea attach`, or **Stop tasks & exit** to shut down the host and close once confirmed. Run `/stop-host` at any time to stop the host and all its Sessions. Multiple windows can attach to one host, sharing conversations while keeping independent drafts, selections, and scroll positions.

## Scope

The baseline workflow is compose, send, inspect progress and retained outputs, control work, and recover from errors—fully reachable by keyboard, with selectable conversation text and text clipboard support.

Path completion (`@path`) and retained-output inspection are baseline. The local path picker browses filesystem metadata, and retained tool outputs can include diffs. Arbitrary selection in every panel, folded paste, timing-based paste detection, and custom themes are optional.

Use `galatea -c` to open the most recently active open root Session in the current working directory or `galatea -r <selector>` to open a specific Session. See [Commands](configuration.md#commands) for launch options and one-shot execution.

## Interaction principles

- **Independent inspection**: Browsing panels, reading history, and copying text never submit messages, change permissions, or start model requests. Leaving a view never cancels work.
- **Explicit targets and effects**: Operations stay bound to the Session, directory, request, and editor revision active when triggered; late replies never overwrite newer state or clear newer errors. Stop and Compact run directly, Close confirms before ending a Session, and Config applies choices immediately (`Left`/`Right`) and commits text edits on `Enter`.
- **Honest status and draft recovery**: Admission, execution, and task success are distinct states. Sending clears the submitted draft; if admission fails or is unconfirmed, the prompt restores into an empty composer or appears in Alerts for copying/restoring when newer text is present. Unresolved recoveries guard keyboard exit, while `/exit` remains available.
- **Literal content**: Copying preserves original source whitespace, newlines, and punctuation without soft wraps or UI decoration, and never substitutes live disk files for retained evidence. Folded, paged, truncated, or unavailable sources are labeled explicitly.
- **Follow and presentation**: The transcript auto-scrolls only when at the bottom with no selection. Labels rely on text and ANSI styling (bold, dim, underline, reverse) rather than color alone, and tool entries render host summaries generically without hardcoding tool names.

## Local shell commands

Type `!` at the start of the composer to switch to Shell mode. Commands run under your local user account in the displayed folder with immediate EOF on stdin (`cd` affects only that command). Press `Esc` when idle—or `Backspace` on an empty shell draft—to switch back to chat; chat and shell drafts stay separate.

- Agent Stop never interrupts your local `!` command; press `Esc` to interrupt it, and closing the client cleans up running commands and descendants.
- Toggle **Share output** before launching to include the command's output as chat context without triggering a model reply. With sharing off, output stays local to the window.
- See [Subprocess lifetime](execution.md#subprocess-lifetime) for process cleanup behavior.

## Keys and commands

Bindings are fixed (standard terminal aliases like `Ctrl+I`/`Tab` and `Ctrl+M`/`Enter` work identically). Open menus trap focus until dismissed; `Tab`/`Shift+Tab` cycle visible controls inside the active surface.

| key | action |
|---|---|
| `Enter` | Run selected `/` or `Ctrl+P` command, send chat/shell input, commit an inline setting, or confirm a panel action |
| `Shift+Enter`, `Alt+Enter` | Insert a newline in the editor (when reported by the terminal) |
| `/` (composer start) | Open the inline command menu above the composer (paths with a second `/` like `/etc/hosts` stay literal) |
| `!` (composer start) | Switch to local Shell mode |
| `?` (empty chat composer) | Open the inline shortcut tray below the composer |
| `@` (start or after space) | Open local working-directory path completion; choosing inserts literal `@path ` text |
| `Ctrl+P` | Open the centered Omni-Palette while preserving the draft |
| `Ctrl+R` | Search previous prompts for the active input mode (chat or shell) |
| `Ctrl+G` | Edit the composer or a supported multiline panel field in an external editor |
| `Ctrl+V` | Paste a bitmap or copied image file from the clipboard into private Session chat |
| `Backspace` (empty chat composer) | Remove the last pending image |
| `Alt+P` | Open the model and reasoning effort picker |
| `Shift+Tab` | Cycle Auto, Ask, and Plan from the composer or conversation (from Bypass, select Ask); move to the previous control inside panels, Channels, and Shell mode |
| `Alt+V` | Hide or show the UI over an active avatar |
| `m` / `M` | Cycle and save the avatar display while the UI is hidden. Both stages cycle through `chars`, `pixel`, and `braille`. PMX adds a preferred image protocol when available or explicitly selected. |
| `c` / `C` | Toggle and save `color` or `mono` on either hidden stage. The hint bar shows save errors. |
| `Tab` (UI hidden) | Cycle PMX camera framing or save the next healthy 2D companion pack |
| `Esc` | Dismiss menus, cancel inline edits, clear filters, dismiss `/` completion, interrupt running work, leave idle Shell mode, or (double-press when empty and idle) rewind/edit a prior prompt |
| `Ctrl+C` | Inside menus, match `Esc` filter/edit/back behavior; in the composer, interrupt running work, clear draft text (undoable) and pending images, or exit an empty eligible composer |
| `Ctrl+D` | Exit from an empty focused chat composer (asking if work is running); otherwise delete forward |
| `Tab` | Complete selected `/` command or `@` path, or move to the next control |
| `Up`, `Down` | Navigate command lists, panel rows, or prompt history from an empty composer |
| `Left`, `Right` | Expand/collapse Session children and filesystem trees, cycle Config options, move across action buttons, or move the editor cursor |
| `Alt+Left`, `Alt+Right` (`Alt+[`, `Alt+]`) | Go Back/Forward in the path picker |
| `Alt+Left` (panels closed) | Return from a member's private Session to its channel |
| `Ctrl+Left`, `Ctrl+Right` | Move by word in an editor |
| `Shift+Arrows` | Extend selection in an editor or reader |
| `Home`, `End` / `Ctrl+Home`, `Ctrl+End` | Move to line boundary / draft boundary |
| `Ctrl+A`, `Ctrl+E` | Move to start / end of logical editor line |
| `Ctrl+U`, `Ctrl+K`, `Ctrl+W`, `Ctrl+_` | Kill to line start, kill to line end, kill previous word, undo |
| `PageUp`, `PageDown`, `Space` | Scroll reader viewport; `Space` starts or finishes keyboard selection |
| Left drag / double-click | Copy a selected range or word |
| **Copy selection** | Copy the active reader or editor selection |

Additional input details:

- **Filter clearing (`Esc` / `Ctrl+C`)**: In Config, Sessions, Tools, and the path picker, `/` on the list activates the top-rule filter without moving list rows. `Enter` submits and returns to the list. The first `Esc` clears an active filter and returns to the list, even when the input is empty. The next closes the panel. Search clears its query before closing. Covered forms return to their parent view.
- **Prompt history**: With no selection, `Up` on the first visual row (including any single-line prompt) recalls the previous prompt immediately, and `Down` on the bottom visual row steps forward to newer prompts and back to empty. `Ctrl+R` switches the composer itself into inline history search (`⌕ ` prompt, stashing the current draft) with a compact match list above the composer ordered oldest at the top and newest selected at the bottom. Type to filter, use `Up`/`Down` or `Ctrl+R` to step matches, press `Enter` to load the selected prompt for editing, or press `Esc`/`Ctrl+C` to cancel and restore the original draft without interrupting active work.
- **Paste and newlines**: Bracketed paste into an empty composer inserts one literal, undoable edit (including `/`, `!`, `@`, `?`, and newlines). Pasting after an already-typed argument-taking slash command prefix (such as `/btw ` or `/compact `) preserves command intent, including multiline arguments up to the command limit; oversized arguments stay in the draft with feedback instead of sending as ordinary chat. A trailing `\` stays literal on `Enter`; use `Shift+Enter` or `Alt+Enter` for newlines.
- **Guarded exit**: While an interruption is pending, `Ctrl+C` neither clears nor exits. `Ctrl+D` exits only from an empty focused chat composer with no open overlay; neither is a copy shortcut, and there is no double-press exit gesture.

### External editor

Press `Ctrl+G` with the composer focused, or choose `/editor` from the command palette. Multiline panel fields also support `Ctrl+G` and **Edit in $EDITOR**. These include instructions, profile prompts, permission rules, `shell.pass_env`, and MCP arguments and environment names. Galatea restores the terminal to normal mode while the editor runs, so `Ctrl+C` goes to the editor. The client resumes with pending updates. A successful save normalizes CRLF and CR line endings to LF and updates the draft as one undoable edit if the same draft revision is still current. A nonzero exit, invalid UTF-8, or text above the message byte limit leaves the draft in place and shows feedback. A panel result applies only to its originating scope and revision. If the form closed or changed, Alerts retains the edited text for copying and recovery. See [External editor and clipboard helpers](configuration.md#external-editor-and-clipboard-helpers).

### Copy text

Drag across visible text to select it and copy on release; while dragging in the conversation transcript, use the mouse wheel to scroll and extend the selection across viewports. A stationary release activates a button, link, collapsible block, or list row. Double-click a word to copy it. Readers and text editors select from their source, and the PMX stage keeps its camera gestures. Frame selection copies displayed text, skips decorative borders, rules, and avatar artwork, and rejoins soft-wrapped lines. The frame highlight clears on the next key or mouse press, resize, focus loss, or surface change.

Use **[Copy selection]** in the footer or panel when you select text with the keyboard or want to copy the same reader or editor selection again. A successful explicit reader copy clears that selection. Editor selections remain available for another copy. Failed delivery preserves the selection, and **[Retry copy]** resends the captured frame text if the clipboard is busy or delivery fails.

Over SSH or Mosh, `/copy`, selections, code-block buttons, item menus, and Alerts draft copies send text back to the originating terminal through OSC 52. The footer shows **Copy request sent to terminal.** after the client writes the request, and a successful local clipboard helper shows **Copied.** Completed confirmation notices dismiss automatically after 2.5 seconds or on the next keypress. The receiving terminal decides whether to update its clipboard. See [External editor and clipboard helpers](configuration.md#external-editor-and-clipboard-helpers) for routing, size limits, and tmux setup.

### Image attachments

In private Session chat, press `Ctrl+V` or use `/paste` after copying a bitmap, a single image file from your file manager, or its path as plain text. The client stages a private temporary copy. It accepts PNG, JPEG, GIF, and WebP up to 20 MiB each, and checks a copied file's extension against its image signature.

Up to eight images can wait in a draft. Each image has a removable pill above the composer. `Enter` can send an image by itself. Shell drafts and Channel posts accept text.

Refused and unconfirmed messages retain their pending images for recovery alongside the text. The native attachment passes through the host's [message protocol](client.md#messages). Bracketed paste continues to insert literal text.

### Avatar overlay

The [avatar](avatar.md#interaction) fills supported viewports behind the UI. Drag or scroll on the empty landing screen to move the PMX camera. Enter viewing mode with `Alt+V` or **Alt+V Hide UI**. Press `Esc` or `Alt+V`, or click **Esc show UI**, to return to the same draft and controls. The hidden stage consumes composer and palette input. Display, color, 2D character switching, and PMX framing have individual controls along the bottom.

### Layout and status bars

The transcript fills the work pane in one column. A compact strip above it shows the parent link and active (`Running` or `Waiting`) direct child Sessions (displaying each child's delegated task summary) or channel members, at every width where the conversation is visible. Completed or idle children stay in **Sessions**. Click entries to follow them. **Sessions** opens the Session browser. **Members** opens the active channel's member list, including entries outside the strip.

The top rule, `horizon`, shows the model, reasoning effort, context usage, and current Session or connection alerts. Click the model button to open its picker, or click the percentage/token readout to open Context (the progress bar itself is visual only). **↓ N new lines · End** returns to the latest output and refocuses the composer when no selection or panel is active, prefixing a spinner when work is running while scrolled up. Scrolling back to the bottom of the transcript also returns focus to the composer. When the active private Session has a non-empty [`todo`](agent.md#todo-checklist) list, a compact strip sits immediately above `horizon` (taking zero rows when empty or cleared). Collapsed, it occupies one row with the done count and active, blocked, skipped, and pending status summary; click it or press `Enter` on the strip to expand up to eight scrollable rows. The strip collapses automatically on Session switch or clear, hides while trays, docks, or panels are open, and yields height first to keep at least four transcript rows visible.

The prompt glyph shows the input mode (`❯` for chat, `!` for shell) and shares its semantic color with the bottom-left permission mode label in `datum` (`auto`, `ask`, `plan`, `bypass`). Type ahead during execution to steer the active Session; `Ctrl+U` deletes to line start and deletes the preceding line break when at column 0. Click **Send** or **Run** to submit and **Stop** to interrupt when available. The bottom rule, `datum`, shows the colored permission mode, directory, shortcuts, and live notices (with folder text yielding first on narrow widths so the mode label stays visible). Click the directory to open its picker, the permission label to cycle eligible modes, and **? keys** to open the scrollable shortcut tray. Notice text and notice action buttons have separate hit areas.

User messages render with a non-selectable magenta left bar (`▐ `) and thin horizontal rules above and below without opaque cards, keeping optional avatars visible behind the transcript. When scrolled up (`not Follow`), a transparent sticky row at the top of the transcript displays the nearest preceding user prompt; clicking it jumps to that prompt (allowing turn-by-turn upward jumps), and it hides automatically while following live output. Conversation prose loads in full automatically. Read-only tool runs fold into semantic trees, and reasoning and tool blocks render as independent blocks separated by a blank row with a non-selectable `┆ ` rail on body lines only. Each collapsed block defaults to a 1-line clipped header plus up to three lines of tail preview (showing an inline spinner on the active block header while running, without collapsing on completion or auto-expanding on error). Hovering any row of a block highlights its header, icon, `┆ ` rail, and collapsed preview text together; clicking anywhere on the header or stationary body (outside links and **Copy** buttons) toggles full expansion. Expanding a tool block switches to an unclipped action/status header and displays formatted full arguments followed by full output and diff, fetching chunked fields independently on demand. Code-block **Copy** preserves source text without gutters, soft wraps, or tree decoration.

### Panels and drawers

Standard Sheets use a fixed viewport share, a one-row embedded title or filter rule, bounded columns, and a pinned bottom keybar with the live scroll range when needed. Compact Docks keep more transcript visible and shrink to their content. Both trap focus and provide a focusable scroll body. The keybar offers **Esc Close**, **Esc Back**, or **Esc Clear filter** for the current Escape action. Click the **/ filter** or **/ search** hint to focus an inline filter. Covering a panel preserves its state and focus.

- **Status (`/status`)** independently refreshes host metrics, active Sessions, and tasks. Select a Session or task to inspect it. Cached Session facts remain readable offline. Status can copy the full directory, Session ID, and model ID.
- **Context (`/context`)** independently shows a segmented input-usage bar, reserved output, category estimates, cumulative spend, cache audit, and largest consumers. Breakdown and Session spend stack vertically. Use **Compact** (`c`) or **Tools** (`t`) when eligible. See [Context breakdown](agent.md#context-breakdown).
- **Config (`/config`)** opens on a single scrollable grouped list (**Setup** when unconfigured, **Session**, **Providers & extensions**, and **Client**). `/` filters across all settings and descriptions in the top rule. Choice rows step inline with `Left`, `Right`, `Space`, or clicking **‹** / **›**; pressing `Enter` or clicking the value opens a compact `ChoicePicker` dock (or a 0–100 integer editor for **Backdrop dim**), where `Esc` cancels with no writes. **Permission mode** steps the active draft or Session inline, while its `ChoicePicker` adds an unchecked **Also save as default for new chats** toggle. **Providers**, **MCP mounts**, and **Lifecycle hooks** open compact collection lists (with **Providers** listing configured providers alongside the five starter presets **Anthropic**, **OpenAI**, **DeepSeek**, **OpenAI-Compatible**, and **ChatGPT** to open the provider form directly). `/avatar` opens Config focused on **Avatar model**. `Subpage` rows open covered views, `ReadOnly` rows remain muted, and Token budget uses a compact covered editor. See [Configuration](configuration.md#backend-configuration) for settings ownership.
- **Quick setup (`/setup`)** opens a single provider/model form sharing the five starter presets from the unconfigured landing screen, Config, or an empty model picker. An active 3D avatar or 2D companion hides the centered landing text. If no model is configured, the bottom bar shows the setup hint and `Enter` opens setup from the empty composer. Credential indicators run local host checks (env presence for API keys and read-only local registration state for ChatGPT); when ChatGPT is selected, Quick Setup shows copyable `galatea auth` commands targeting its default registration and loads visible account models on demand when locally ready while still allowing manual entry. See [Quick setup](configuration.md#quick-setup).
- **Tools (`/tools`)** opens on the capabilities checklist for both existing Sessions and unbound drafts. Rows show selection state, tool name, source badge, and description, with a wrapped scrollable detail pane for the highlighted entry. `Space` or `Enter` toggles, `/` activates the top-rule filter across tool name, description, and source, `Enter` in the filter refreshes from the host, `r` refreshes, and `m` loads another page when available.
- **Select model (`/model`)** shares one unified picker across `/model`, `Alt+P`, and Config **Model**. It groups models by provider, offers **Custom model…**, **Model limits & advanced…**, or **Quick setup…** when no provider exists, and includes **Also save as default for new chats** (checked by default). For ChatGPT providers, the picker displays local items immediately, queries visible account models on demand (with manual refresh), annotates bound models absent from the remote list, keeps manual fallback on error, and discards stale replies when switching providers or closing the panel. When checked, `Enter` applies to the Session or draft first and then saves the global default; if only the default save fails, the applied binding stays and a section-scoped partial-success notice explains the failure. **Classifier model** remains a separate Config subpage.
- **Sessions (`/resume`)** opens on the list. `/` searches loaded titles, excerpts, IDs, and directories. `Enter` in the top-rule search queries the host. On the list, `Enter` opens, `Left`/`Right` collapse/expand children, `d` opens deletion confirmation, `m` loads more, `a` opens an attention destination, and `f` follows up in the parent of the viewed closed child. The tree markers expand or collapse their own rows. **Delete…**, **More**, and **Follow up** run the corresponding shortcuts when eligible. Delete confirmations retain their explicit delete and cancel buttons, including force-subtree confirmation after an active-descendant refusal. **Cancel** receives initial focus. `Tab` switches buttons and `Enter` runs the focused action.
- **Search (`/search`)** uses a one-row conversation query. `Enter` searches, and `Up`/`Down` plus `Enter` open retained results.
- **Alerts (`/warnings`)** retains restore, copy, reconnect, and retry actions for recovered drafts. Use `Tab` to choose an action and `Enter` to run it.
- **Item, Diagnostics, and Call** inspect retained content in bounded columns. Item lists actions with `Up`/`Down` and `Enter`. Diagnostics and Call scroll with arrows and return with `Esc`.

Approval and question docks show numbered choices and a compact one-row custom answer field. Approval subjects appear once in the amber top rule. On an approval choice list, keys `1` through `9` confirm the corresponding option immediately. Digits typed in the answer field stay text. Submit a custom answer with `Enter` or **Submit**. `Esc` dismisses the dock without answering.

Rewind dims later transcript turns, shows a chronological prompt list (oldest at the top, newest selected at the bottom), and scrolls the conversation behind the dock live to each selected prompt as you move through the list or load older turns. Cancelling with `Esc` (or switching conversations before committing) restores the prior scroll position. `Enter` rewinds. **Fork** (`f`) forks before the selected prompt, and **Older** (`l`) loads more turns when available. Rename uses a one-row title field with `Enter` or `Ctrl+S` to save. Close and Leave use compact confirmations. The side-question dock (`/btw <question>`) shows its streamed answer outside shared history and closes with `Esc`.

### Channels

Run `/channels` to open the channel browser with list focus, even while empty or loading. Pick a group or DM to view its timeline, or press `m` on the highlighted room to manage it. Press `g` for a group, `d` for a DM, or `l` to load more rooms. `/` or `Up` from the first row activates the inline top-rule filter over loaded room titles and IDs. `Enter` or `Down` returns to the filtered list. The first `Esc` clears an active filter and returns to the list; the next closes the sheet. **Manage**, **More**, **New group**, and **New DM** expose the same actions by mouse when available. The list refreshes automatically after reconnect.

- **Create and manage**: Choose **New group** or **New DM**, set a title, optionally set a relay budget (1–128; defaults to 6 for peer groups/DMs and 24 for coordinated groups), and add members (a DM requires two). Members can be human handles, open root Sessions, or new Sessions created from a profile with a chosen folder and optional provider/model/effort overrides. In **Manage**, edit the title, budget, and archive state, add, remove, mute, or trigger members, or delete the channel (after confirmation, preserving member Sessions). Use `c` on an eligible selected member to switch between Coordinated and Peer modes; clear or reassign the coordinator before muting or removing that member. The member list uses `m` to mute, `t` to trigger, `x` to remove, and `a` to add. Draft members use `c`, `x`, and `a`. Use **Coord**, **Mute**, **Trigger**, and **Remove** on eligible members. `Ctrl+S` saves or creates from any control.
- **View and navigate**: The browser and header show the group mode, and the member strip marks the coordinator with `[coord]`. Open **Members** for the complete list and choose **Open Session** on a selected Session member. The timeline shows committed messages and live peer or worker text, while the coordinator replies to you in its private Session and uses the channel backstage. Activate any Session member to inspect its private chat, tools, and subagents; press `Alt+Left` (with panels closed), **Back to #channel**, or `/back` to return to the same channel scroll position while new messages keep arriving.
- **Post and respond**: Type `@` to complete member handles (including `@all` in groups) or workspace paths, and press `Enter` to post up to 16 KiB of UTF-8 text (use **As @handle** when a channel has multiple humans). Archived rooms and incomplete DMs block posting. Confirmed refusals recover the draft, while unconfirmed posts across a disconnect stay pending and retry with the exact original request ID so the host returns the original receipt without duplicating messages or wakes. When members need approval or ask questions, the dock scopes each prompt by handle: switch waiting members with `Left`/`Right` from the choice list, open private context with **Open @handle Session**, or stop that member with **Cancel turn**. From an empty channel composer, `Esc` or `Ctrl+C` stops running members; Session-only commands require a private Session, while `/config` returns to your last Session and `/clear` starts a new one.

See [Channels in the client protocol](client.md#channels) for mention routing, relays, and channel persistence.

### Configuration and profile forms

Config marks choices as `‹ value ›`. Use `Left`, `Right`, or `Space` (or click **‹** / **›**) to step inline, or press `Enter` (or click the value) to open the `ChoicePicker` dock (or exact percentage editor for **Backdrop dim**). Rows marked with a trailing `›` open a subpage with `Enter`. The footer shows the selected row's action or marks it read-only. **Avatar color** follows **Avatar display** when a PMX model is configured. For image-based **Avatar display** choices over SSH/Mosh or in tmux/screen, it shows the transport warning. For active 2D **Companion** and **Companion display** choices over SSH/Mosh or in tmux/screen, it suggests lower-bandwidth options.

Config forms edit providers, model limits, classifier model, permissions, shell environment, MCP mounts, and lifecycle hooks. Provider renames update both model sections in the same save, model and classifier forms configure context/output limits, provider-linked **Reasoning summary** choices (`Default` omits the field; incompatible choices reset when switching providers), and **Clear model**, and permission rules and environment allowlists take one entry per line. MCP forms show fields for the selected transport and authentication and trigger live reload on save (if activation fails, a pending banner stays visible so you can review the notice and retry with `/reload`). Hook entries run in display order and can be reordered within each group; stop hooks configure a command and timeout.

`/profiles` opens on the saved [profile](configuration.md#profiles) list, even while empty or loading. `Enter` edits, `n` creates, `s` starts a Session draft in the current directory, `w` chooses another folder, and `d` opens deletion confirmation. `/` or `Up` from the first row activates the inline top-rule name filter. `Enter` or `Down` returns to the filtered list. The first `Esc` clears an active filter and returns to the list; the next closes the sheet. **New profile** remains available with the mouse or `Tab`. Delete confirmation focuses **Cancel** first. `Tab` switches buttons and `Enter` runs the focused action.

Press `Ctrl+S` from any control in an editable Config, profile, or Quick Setup form to save. In single-line text and path fields, `Enter` also saves.

Scalar fields occupy one row. Multiline wells show at least five rows when space allows. In multiline fields, `Enter` inserts a line break, `Tab` and `Shift+Tab` move focus between controls, and `Esc` cancels the drawer. Instructions and profile prompts allow up to 64 KiB of UTF-8, list fields use one entry per line, and MCP arguments accept JSON string notation for empty values or embedded line breaks. Rejected saves keep the form open with your values and the error message.

The **Notifications** preference in Config controls attention alerts when Sessions finish or open a prompt. A focused terminal suppresses attention alerts; unfocused terminals emit them when a Session finishes or opens a prompt. Focus reports affect these alerts independently of [character activity](avatar.md#idle-sleep-and-expressions). `desktop` emits the terminal's supported notification sequence (falling back to a bell), `bell` always rings the terminal bell, and `off` disables notifications. The initial Session snapshot on connect sets the baseline so pre-existing prompts do not re-alert.

The **Client** section also contains **Backdrop dim** (`0`–`100`, default `60`), **Companion**, **Companion display**, **Companion color**, and **Companion emotes**. Display selects `chars` (default), `pixel`, or `braille`. Color selects `color` (default) or `mono` for any display. Config and the hidden-stage shortcuts share the saved preferences. With a PMX model configured, **Companion** is read-only and shows `inactive (3D set)`. Clearing **Avatar model** restores the saved companion choices. The display, color, and emote rows are hidden while PMX is configured or **Companion** is `off`. See [2D companion setup](avatar.md#use-a-2d-companion) for packs, model matching, and viewport limits.

### Settings path picker

Click the working directory in `datum` or activate any path row in Config to browse the local filesystem (starting from the saved path, conversation working directory, or home folder). The tree receives focus immediately. Controls stay fixed in one top action bar while listings load. `Esc` clears the filter and returns to the tree before a second `Esc` cancels.

| action | input |
|---|---|
| Navigate and expand | `Up`/`Down` move rows, `Left`/`Right` collapse or expand folders inline, and `Space` toggles expansion |
| Open folder or pick file | `Enter` or click |
| Folder history | `Alt+Left` / `Alt+Right` (Back / Forward) |
| Parent or home | Activate `../`, press `Backspace` in the tree, or `Alt+Home` / **Home** |
| Focus the action bar | Press `Up` from the first tree row or an empty tree to focus **Home** |
| Navigate the action bar | `Left`/`Right` move between enabled buttons, `Enter`/`Space` activate, and `Down` returns to the tree |
| Filter or jump | Press `/` from the tree or action bar, or `Up` from the action bar, to focus the filter/path input. `Down` returns to the tree. `Enter` applies a name filter or resolves an absolute/`~/...` path |
| Confirm or clear | **Select this folder** confirms the open folder; **Clear** clears optional fields (clearing Avatar **Model** disables the avatar) |

Folder pickers preview files marked with `·`. File pickers filter to matching extensions by default; `Alt+A` (**All files**) shows all files and `Alt+H` (**Show dotfiles**) reveals hidden entries. Click **Back** or **Forward** to traverse folder history. Browsing reads only local metadata and returns to the composer or originating Config row on confirm or `Esc`.

### Slash and omni-palette commands

Type `/` at composer start to open a borderless, flush Inline Tray containing slash commands only. Equal match scores sort alphabetically. Inapplicable commands stay hidden until searched, then show muted reasons. `Ctrl+P` opens the centered Omni-Palette for commands, Sessions, models, channels, profiles, avatar, and recovery actions. `?` opens a separate inline shortcut tray below the composer. Root commands:

| command | action |
|---|---|
| `/clear` (`/new`) | Start a new chat in the launch directory (keeps existing chats running) |
| `/resume` (`/sessions`) | Resume a previous chat |
| `/model` | Switch model and reasoning effort |
| `/setup` | Configure a provider and model |
| `/config` (`/settings`) | Edit Session, defaults, extensions, and client settings |
| `/reload` | Reload MCP servers and Skills from application data |
| `/profiles` | Manage role templates and start a draft from one |
| `/channels` | Browse and manage groups and DMs |
| `/tools` (`/permissions`, `/access`) | Manage allowed tools for the Session |
| `/avatar` | Open Avatar settings in Config |
| `/status` | Inspect Session, connection, model, and usage |
| `/context` | Inspect the current Session's context window and spend |
| `/editor` | Open the draft in the external editor |
| `/paste` | Paste a bitmap or copied image file from the clipboard |
| `/compact` | Summarize the chat to free context |
| `/plan` | Toggle read-only Plan mode for the current draft or Session (returns to Auto or Ask, including when entered from Bypass) |
| `/rewind` | Rewind or fork from an earlier prompt |
| `/copy` | Copy the last completed assistant Markdown reply (without reasoning or decoration) |
| `/search` | Search text in the current chat |
| `/exit` (`/quit`) | Leave Galatea (prompts when work is running) |

Search `/` for secondary slash commands: `back`, `rename`, `fork`, `warnings`, `stop`, `close`, `help`, `stop-host`, `answer`, `permission-mode`, and use `Ctrl+P` for **Hide UI** / **Show UI**, **Avatar: Display**, **Avatar: Diagnostics**, and **Avatar: Reset camera** when an avatar is configured.

Read-only Status and Alerts stay usable offline, and backend rules remain authoritative when executing any selected action.
