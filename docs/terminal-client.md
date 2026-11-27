# Terminal client

This guide covers how to use Galatea's terminal interface, its key bindings, panels, and local commands.

For related details, see [Client protocol](client.md) for wire messages, [TUI architecture](tui-architecture.md) for state and rendering, [Client acceptance](testing.md#client-acceptance) for test requirements, and [Implementation status](status.md#client) for known gaps.

The terminal client attaches to the shared background host. Use `/exit` to leave: if work is running, choose **Leave running** to detach and return later via `galatea attach`, or **Stop tasks & exit** to shut down the host and close once confirmed. Run `/stop-host` at any time to stop the host and all its Sessions. Multiple windows can attach to one host, sharing conversations while keeping independent drafts, selections, and scroll positions.

## Scope

The baseline workflow is compose, send, inspect progress and retained outputs, control work, and recover from errors—fully reachable by keyboard, with selectable conversation text and text clipboard support.

Path completion (`@path`) and retained-output inspection are baseline. The client intentionally has no file browser or diff viewer; use the agent's tools or your own editor instead. Arbitrary selection in every panel, folded paste, timing-based paste detection, and custom themes are optional.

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
| `?` (empty chat composer) | Open the **Shortcuts** drawer |
| `@` (start or after space) | Open local working-directory path completion; choosing inserts literal `@path ` text |
| `Ctrl+P` | Open the command palette while preserving the draft |
| `Ctrl+R` | Search previous prompts for the active input mode (chat or shell) |
| `Ctrl+G` | Edit the focused composer draft in an external editor when panels are closed |
| `Ctrl+V` | Paste a bitmap or copied image file from the clipboard into private Session chat |
| `Backspace` (empty chat composer) | Remove the last pending image |
| `Alt+P` | Open the model and reasoning effort picker |
| `Shift+Tab` | Cycle Auto, Ask, and Plan from the composer or conversation (from Bypass, select Ask); move to the previous control inside panels, Channels, and Shell mode |
| `Alt+V` | Hide or show the UI over an active avatar |
| `Shift+M` | Cycle avatar display modes while the UI is hidden |
| `Esc` | Dismiss menus, cancel inline edits, clear filters, dismiss `/` completion, interrupt running work, leave idle Shell mode, or (double-press when empty and idle) rewind/edit a prior prompt |
| `Ctrl+C` | Inside menus, match `Esc` filter/edit/back behavior; in the composer, interrupt running work, clear draft text (undoable) and pending images, or exit an empty eligible composer |
| `Ctrl+D` | Exit from an empty focused chat composer (asking if work is running); otherwise delete forward |
| `Tab` | Complete selected `/` command or `@` path, or move to the next control |
| `Up`, `Down` | Navigate command lists, panel rows, or prompt history from an empty composer |
| `Left`, `Right` | Switch `Status · Context · Config` tabs on the tab bar, open focused Session on `Right`, cycle Config options, move across action buttons, or move cursor in editors |
| `Alt+Left`, `Alt+Right` (`Alt+[`, `Alt+]`) | Switch `Status · Context · Config` tabs from any Inspector control or go Back/Forward in the path picker |
| `Alt+Left` (panels closed) | Return from a member's private Session to its channel |
| `Ctrl+Left`, `Ctrl+Right` | Move by word in an editor |
| `Shift+Arrows` | Extend selection in an editor or reader |
| `Home`, `End` / `Ctrl+Home`, `Ctrl+End` | Move to line boundary / draft boundary |
| `Ctrl+A`, `Ctrl+E` | Move to start / end of logical editor line |
| `Ctrl+U`, `Ctrl+K`, `Ctrl+W`, `Ctrl+_` | Kill to line start, kill to line end, kill previous word, undo |
| `PageUp`, `PageDown`, `Space` | Scroll reader viewport; `Space` starts or finishes keyboard selection |
| Right-click | Copy active pointer selection and clear it on success |

Additional input details:

- **Filter clearing (`Esc` / `Ctrl+C`)**: In **Sessions** and **Search**, `Esc`/`Ctrl+C` clears a non-empty filter when the filter field is focused. In **Config**, **Tools**, and **Prompt history**, it clears a non-empty filter regardless of which control has focus. Pressing again on an empty filter steps back. Inside an inline settings editor, either key cancels the edit.
- **Prompt history**: `Up` recalls history only from an empty composer or unchanged recalled text at a boundary (`Down` past newest restores empty). `Ctrl+R` opens **Filter history…** (distinct prompts for the active mode, newest first); `Enter` loads the match for editing, `Esc` clears the filter or returns to your draft.
- **Paste and newlines**: Bracketed paste into an empty composer inserts one literal, undoable edit (including `/`, `!`, `@`, `?`, and newlines). Pasting after an already-typed argument-taking slash command prefix (such as `/btw ` or `/compact `) preserves command intent, including multiline arguments up to the command limit; oversized arguments stay in the draft with feedback instead of sending as ordinary chat. A trailing `\` stays literal on `Enter`; use `Shift+Enter` or `Alt+Enter` for newlines.
- **Guarded exit**: While an interruption is pending, `Ctrl+C` neither clears nor exits. `Ctrl+D` exits only from an empty focused chat composer with no open overlay; neither is a copy shortcut, and there is no double-press exit gesture.

### External editor

Press `Ctrl+G` with the composer focused, or choose `/editor` from the command palette. Close any open panel first. Galatea restores the terminal to normal mode while the editor runs, so `Ctrl+C` goes to the editor. The client resumes with pending updates. A successful save normalizes CRLF and CR line endings to LF and updates the draft as one undoable edit if the same draft revision is still current. A nonzero exit, invalid UTF-8, or text above the message byte limit leaves the draft in place and shows feedback. See [External editor and clipboard helpers](configuration.md#external-editor-and-clipboard-helpers).

### Copy text

Over SSH or Mosh, `/copy`, selections, code-block buttons, item menus, and Alerts draft copies send text back to the originating terminal through OSC 52. The footer shows **Copy request sent to terminal.** after the client writes the request. The receiving terminal decides whether to update its clipboard. A successful local clipboard helper shows **Copied.** An explicit selection copy clears the matching selection on success and preserves it on failure. See [External editor and clipboard helpers](configuration.md#external-editor-and-clipboard-helpers) for routing, size limits, and tmux setup.

### Image attachments

In private Session chat, press `Ctrl+V` or use `/paste` after copying a bitmap, a single image file from your file manager, or its path as plain text. The client stages a private temporary copy. It accepts PNG, JPEG, GIF, and WebP up to 20 MiB each, and checks a copied file's extension against its image signature.

Up to eight images can wait in a draft. Each image has a removable pill above the composer. `Enter` can send an image by itself. Shell drafts and Channel posts accept text.

Refused and unconfirmed messages retain their pending images for recovery alongside the text. The native attachment passes through the host's [message protocol](client.md#messages). Bracketed paste continues to insert literal text.

### Avatar overlay

When enabled at 20×8 cells or larger, the [avatar](avatar.md#interaction) fills the terminal behind the UI. Drag or scroll on the empty landing screen to move the camera, press `Alt+V` to hide or show the UI (keeping your draft intact), and press `Esc`, `Alt+V`, or `Enter`—or start typing/pasting—to restore it. See [Terminal avatar](avatar.md#interaction) for full camera and display controls.

### Layout and status bars

- **Top-to-bottom layout**: The transcript starts at row 0 and grows downward. On wide terminals, the Live Rack shows active child Sessions beside the transcript. Colors adapt automatically to the terminal's native background (falling back to ANSI 16 when the background is unreported).
- **Horizon bar** (above the composer): Shows model, reasoning effort, context percentage, token spend or budget, connection/Session badges, active subagent count, compact title, and clickable `!N` alerts when relevant. Idle zero-state clutter stays hidden.
- **Supporting footer** (below the composer): Prioritizes required actions and live notices (`✓` confirmation, `!` error), otherwise showing permission mode, working directory, Git branch, and contextual shortcuts (`Enter Send`, `Alt+V Hide UI`, **Answer question**, etc.).
- **Docked gates**: `Question`, `Rewind`, `Rename`, `Close`, and `Leave` dock below the transcript so the conversation stays visible. Permission approvals require selecting a choice and pressing `Enter`. `Rewind` highlights the selected prompt and dims later turns. Press `Enter` on a prompt or choose **Rewind conversation** to move the conversation back and restore the prompt in the composer. **Fork before prompt** opens a new Session and **Load older turns** extends the list.

### Panels and drawers

Inspector, Tools, Model, Profiles, path pickers, and browsers open as full-width bottom drawers replacing the composer, keeping focus and pointer input trapped until dismissed. Covering a panel preserves its filters and focus; reopening a dismissed browser starts fresh.

- **Status**: Opening Status or selecting its tab refreshes the live host metrics and the list of active Sessions and unfinished tasks. Select a Session or task to jump to it. Session facts include its profile, child workspace access, model, context estimate, and token use. The drawer shows cached Session facts when disconnected.
- **Context (`/context`)**: The usage bar compares estimated input with the available input window. The panel shows reserved output, estimated usage by category, retained images and microcompacted results, cumulative token spend and cache hit rate, a compact cache-audit summary line when recorded assistant usage exists, and the five largest consumers. Choose **Compact now** or **Manage tools** from the panel, or run `/compact [focus]` from the composer to steer the summary. Context refreshes on Session changes and when you return from Tools. See [Context breakdown](agent.md#context-breakdown).
- **Side question (`/btw <question>`)**: Sends a one-turn read-only question against an idle Session's context and shows the reply in a dismissible local panel without adding to the shared transcript. Press `Esc` to dismiss the panel; `/btw` stays out of reconnect replay and does not block Stop or other requests on the same connection.
- **Config**: **Filter** searches Session, Global, and Avatar rows. Session rows edit the binding or prepare a new Session. Activate **Permission mode** to cycle Auto, Ask, Plan, and Bypass. The horizon shows **Plan · read-only** while Plan is active. A draft can select a profile, set raw prompt and instructions, and choose default tools or an explicit list. An empty explicit list creates a chat-only Session. Profile, raw prompt, and instructions apply at creation. After creation the rows are read-only and allowed tools are edited through **Tools**.
- **Tools (`/tools`)**: Searchable checklist over the host tool catalog. `Enter`/`Space` toggles a tool for the current Session, `Enter` in **Search tools…** queries the host, and **Load more** pages results.
- **Select model (`/model`)**: `Up`/`Down` moves across named provider groups. Each group includes **Custom model…**. `Left`/`Right` sets reasoning effort and `Enter` applies the selection to the current Session or draft. A connected client with a versioned snapshot also saves the selection as defaults when no settings write is pending.
- **Resume chat (`/resume`)**: **Search…** filters loaded chats by title, excerpt, ID, or directory. Press `Enter` in the search field to query the host. **Delete** asks for confirmation before removing the focused Session and its descendants. Open Sessions require **Force delete**. A refusal due to an active descendant offers **Force delete subtree** as a second confirmation.
- **Alerts**: Select text inside Alerts to copy it; use `/copy` or code-block copy buttons for conversation text.

### Channels

Run `/channels` to open the channel browser, pick a group or DM to view its timeline, or choose **Manage** on the highlighted room. Use **Load more** to page through rooms; the list refreshes automatically after reconnect.

- **Create and manage**: Choose **New group** or **New DM**, set a title, optionally set a relay budget (1–128; defaults to 6 for peer groups/DMs and 24 for coordinated groups), and add members (a DM requires two). Members can be human handles, open root Sessions, or new Sessions created from a profile with a chosen folder and optional provider/model/effort overrides. In **Manage**, edit the title, budget, and archive state, add, remove, mute, or trigger members, or delete the channel (after confirmation, preserving member Sessions). Use **Set coordinator** or **Clear coordinator** on an eligible Session or profile member to switch between Coordinated and Peer modes; clear or reassign the coordinator before muting or removing that member.
- **View and navigate**: The browser and header show the group mode, and the member rack (wide terminals) or member strip (narrow terminals) marks the coordinator with `[coord]`. The timeline shows committed messages and live peer or worker text, while the coordinator replies to you in its private Session and uses the channel backstage. Activate any Session member to inspect its private chat, tools, and subagents; press `Alt+Left` (with panels closed), **Back to #channel**, or `/back` to return to the same channel scroll position while new messages keep arriving.
- **Post and respond**: Type `@` to complete member handles (including `@all` in groups) or workspace paths, and press `Enter` to post up to 16 KiB of UTF-8 text (use **As @handle** when a channel has multiple humans). Archived rooms and incomplete DMs block posting, and refused or unconfirmed posts restore into an empty draft or Alerts. When members need approval or ask questions, the dock scopes each prompt by handle: switch waiting members with `Left`/`Right` from the choice list, open private context with **Open @handle Session**, or stop that member with **Cancel turn**. From an empty channel composer, `Esc` or `Ctrl+C` stops running members; Session-only commands require a private Session, while `/config` returns to your last Session and `/clear` starts a new one.

See [Channels in the client protocol](client.md#channels) for mention routing, relays, and channel persistence.

### Configuration and profile forms

Global Config rows open forms for providers, default model, classifier model, permissions, shell environment, MCP mounts, and lifecycle hooks. Provider renames update both model sections in the same save, model forms configure context/output limits and **Clear model**, and permission rules and environment allowlists take one entry per line. MCP forms show fields for the selected transport and authentication and trigger live reload on save (if activation fails, a pending banner stays visible so you can review the notice and retry with `/reload`). Hook entries run in display order and can be reordered within each group; stop hooks configure a command and timeout.

`/profiles` lists saved [profiles](configuration.md#profiles) for editing, creation (**New profile**), or confirmed deletion (**Delete**). Choose **Start Session** to open a fresh draft in the current working directory, or **Choose directory…** to launch in another folder.

Press `Ctrl+S` from any control in an editable Config, profile, or Quick Setup form to save. In single-line text and path fields, `Enter` also saves.

In multiline fields, `Enter` inserts a line break, `Tab` and `Shift+Tab` move focus between controls, and `Esc` cancels the drawer. Instructions and profile prompts allow up to 64 KiB of UTF-8, list fields use one entry per line, and MCP arguments accept JSON string notation for empty values or embedded line breaks. Rejected saves keep the form open with your values and the error message.

The **Notifications** preference in Config controls attention alerts when Sessions finish or open a prompt. A focused terminal suppresses alerts for the visible Session and for members of the visible channel. `desktop` emits the terminal's supported notification sequence (falling back to a bell), `bell` always rings the terminal bell, and `off` disables notifications. The initial Session snapshot on connect sets the baseline so pre-existing prompts do not re-alert.

### Settings path picker

Run `/cd` from the composer or activate any path row in Config to browse the local filesystem (starting from the saved path, conversation working directory, or home folder). Controls stay fixed in one top action bar while listings load.

| action | input |
|---|---|
| Navigate and expand | `Up`/`Down` move rows; `Left`/`Right` collapse/expand folders inline; `Space` toggles expansion |
| Open folder or pick file | `Enter` or click |
| Folder history | `Alt+Left` / `Alt+Right` (Back / Forward) |
| Parent or home | Activate `../`, press `Backspace` in the tree, or `Alt+Home` / **Home** |
| Filter or jump | Type in **Filter / Path**, or paste an absolute/`~/...` path and press `Enter` |
| Confirm or clear | **Select this folder** confirms the open folder; **Clear** clears optional fields (clearing Avatar **Model** disables the avatar) |

Folder pickers preview files marked with `·`. File pickers filter to matching extensions by default; `Alt+A` (**All files**) shows all files and `Alt+H` (**Show dotfiles**) reveals hidden entries. Browsing reads only local metadata and returns to the composer or originating Config row on confirm or `Esc`.

### Slash and omni-palette commands

Type `/` at composer start or press `Ctrl+P` to open the two-column command menu (unavailable actions explain why in the description column). Root commands in display order:

| command | action |
|---|---|
| `/clear` (`/new`) | Start a new chat in the launch directory (keeps existing chats running) |
| `/resume` (`/sessions`) | Resume a previous chat |
| `/model` | Switch model and reasoning effort |
| `/config` (`/settings`) | Edit Session, Global, and Avatar settings |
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
| `/cd` | Open the working-directory picker |
| `/copy` | Copy the last completed assistant Markdown reply (without reasoning or decoration) |
| `/search` | Search text in the current chat |
| `/exit` (`/quit`) | Leave Galatea (prompts when work is running) |

Search in `Ctrl+P` or `/` for secondary commands: `back`, `rename`, `fork`, `warnings`, `stop`, `close`, `help`, `stop-host`, `answer`, `permission-mode`, plus **Hide UI** / **Show UI**, **Avatar: Display**, **Avatar: Diagnostics**, and **Avatar: Reset camera** when an avatar is configured.

Read-only Status and Alerts stay usable offline, and backend rules remain authoritative when executing any selected action.
