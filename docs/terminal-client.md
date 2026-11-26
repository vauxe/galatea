# Terminal client

This guide covers how to use Galatea's terminal interface, its key bindings, panels, and local commands.

For related details, see [Client protocol](client.md) for wire messages, [TUI architecture](tui-architecture.md) for state and rendering, [Client acceptance](testing.md#client-acceptance) for test requirements, and [Implementation status](status.md#client) for known gaps.

The terminal client attaches to the shared background host. Use `/exit` to leave: if work is running, choose **Leave running** to detach and return later via `galatea attach`, or **Stop tasks & exit** to shut down the host and close once confirmed. Run `/stop-host` at any time to stop the host and all its Sessions. Multiple windows can attach to one host, sharing conversations while keeping independent drafts, selections, and scroll positions.

## Scope

The baseline workflow is compose, send, inspect progress and retained outputs, control work, and recover from errors—fully reachable by keyboard, with selectable conversation text and native clipboard support.

Path completion (`@path`) and retained-output inspection are baseline. The client intentionally has no file browser or diff viewer; use the agent's tools or your own editor instead. Arbitrary selection in every panel, folded paste, timing-based paste detection, custom themes, and OSC 52 are optional.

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
| `Shift+Tab` | Cycle Auto, Ask, and Plan from the composer or conversation. From Bypass, select Ask. Inside panels, Channels, and local Shell mode, move to the previous control. |
| `Alt+V` | Hide or show the UI over an active avatar |
| `Shift+M` | Cycle avatar display modes while the UI is hidden |
| `Esc` | Dismiss menus, cancel inline edits, clear filters, dismiss `/` completion, interrupt running work, leave idle Shell mode, or (double-press when empty and idle) rewind/edit a prior prompt |
| `Ctrl+C` | Inside menus, same filter/edit/back behavior as `Esc`. In the composer, interrupt running work, clear draft text and pending images, or exit an empty eligible composer. Text clearing is undoable. |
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
- **Paste and newlines**: Bracketed paste inserts one literal, undoable edit (including `/`, `!`, `@`, `?`, and newlines). A trailing `\` stays literal on `Enter`; use `Shift+Enter` or `Alt+Enter` for newlines.
- **Guarded exit**: While an interruption is pending, `Ctrl+C` neither clears nor exits. `Ctrl+D` exits only from an empty focused chat composer with no open overlay; neither is a copy shortcut, and there is no double-press exit gesture.

### External editor

Press `Ctrl+G` with the composer focused, or choose `/editor` from the command palette. Close any open panel first. Galatea restores the terminal to normal mode while the editor runs, so `Ctrl+C` goes to the editor. The client resumes with pending updates. A successful save normalizes CRLF and CR line endings to LF and updates the draft as one undoable edit if the same draft revision is still current. A nonzero exit, invalid UTF-8, or text above the message byte limit leaves the draft in place and shows feedback. See [External editor and clipboard helpers](configuration.md#external-editor-and-clipboard-helpers).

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

- **Status**. Opening Status or selecting its tab refreshes the live host metrics and the list of active Sessions and unfinished tasks. Select a Session or task to jump to it. Session facts include its profile, child workspace access, model, context estimate, and token use. The drawer shows cached Session facts when disconnected.
- **Context (`/context`)**. The usage bar compares estimated input with the available input window. The panel shows reserved output, estimated usage by category, retained images and microcompacted results, cumulative token spend and cache hit rate, and the five largest consumers. Choose **Compact now** or **Manage tools** from the panel. Context refreshes on Session changes and when you return from Tools. See [Context breakdown](agent.md#context-breakdown).
- **Config**. **Filter** searches Session, Global, and Avatar rows. Session rows edit the binding or prepare a new Session. Activate **Permission mode** to cycle Auto, Ask, Plan, and Bypass. The horizon shows **Plan · read-only** while Plan is active. A draft can select a profile, set raw prompt and instructions, and choose default tools or an explicit list. An empty explicit list creates a chat-only Session. Profile, raw prompt, and instructions apply at creation. After creation the rows are read-only and allowed tools are edited through **Tools**.
- **Tools (`/tools`)**: Searchable checklist over the host tool catalog. `Enter`/`Space` toggles a tool for the current Session, `Enter` in **Search tools…** queries the host, and **Load more** pages results.
- **Select model (`/model`)**. `Up`/`Down` moves across named provider groups. Each group includes **Custom model…**. `Left`/`Right` sets reasoning effort and `Enter` applies the selection to the current Session or draft. A connected client with a versioned snapshot also saves the selection as defaults when no settings write is pending.
- **Resume chat (`/resume`)**. **Search…** filters loaded chats by title, excerpt, ID, or directory. Press `Enter` in the search field to query the host. **Delete** asks for confirmation before removing the focused Session and its descendants. Open Sessions require **Force delete**. A refusal due to an active descendant offers **Force delete subtree** as a second confirmation.
- **Alerts**: Select text inside Alerts to copy it; use `/copy` or code-block copy buttons for conversation text.

### Channels

Run `/channels` to open the channel browser. Select a group or DM to open its timeline, or choose **Manage** for the highlighted channel. Use **Load more** to page through the list. The browser refreshes when the connection returns.

Choose **New group** or **New DM**, set the title, and add members. The relay budget accepts 1–128. Leave it blank for 6 in a peer group or DM and 24 in a coordinated group. A DM requires two members. A member can be a human handle, an open root Session, or a new Session from a profile. Choose the working directory in the folder picker and optionally override the profile's provider, model, and reasoning effort. In **Manage**, edit the title, relay budget, and archive state, then choose **Save**. In a group, use **Set coordinator** or **Clear coordinator** on an eligible Session or profile member in the creation form, or on a Session member in **Manage**. Clearing the assignment returns the group to Peer mode. Use the member controls to add, remove, mute, or trigger members. Clear or reassign the coordinator before muting or removing that member. Deleting a channel requires confirmation and preserves its members' private Sessions.

The browser and channel header show the group mode. The member rack and strip mark the coordinator with `[coord]`. The timeline shows committed messages and live worker or peer text. The coordinator replies to you in its private Session and uses the channel for backstage work. On wide terminals the member rack sits beside the timeline. On narrow terminals the member strip sits above it.

Activate a Session member to see its private chat, tool context, and subagents. Press `Alt+Left` with the panels closed to return from the private Session to the same channel scroll position. **Back to #channel** and `/back` also return you there. New messages continue arriving while you view the private Session. Inside panels, `Alt+[` and `Alt+]` serve as aliases for switching `Status · Context · Config` tabs and navigating path-picker history.

Type `@` to complete a member handle or a workspace path. Groups also offer `@all`. Press **Enter** to post up to 16 KiB of UTF-8 text. If the channel has multiple humans, activate **As @handle** to cycle the sender. Archived channels and DMs missing a member block posting. The composer keeps unsent text. A refused or unconfirmed post goes back into an empty draft or appears in Alerts if newer text already occupies the draft.

When a member needs approval or asks a question, the dock shows its handle, prompt, and choices. Use the member switcher or **Left** and **Right** from the choice list to navigate multiple waiting members. Submitting an answer advances to the next member. **Open @handle Session** shows private context, and **Cancel turn** stops that member. With an empty channel composer, **Esc** or **Ctrl+C** stops the channel's running members. Session-only commands show a private Session requirement. `/config` returns to the last Session and `/clear` starts a new one.

See [Channels in the client protocol](client.md#channels) for mention routing, relays, and channel persistence.

### Configuration and profile forms

Global Config rows open details for providers, the default model, the classifier model, permissions, the shell environment, MCP mounts, and lifecycle hooks. Provider changes update references from both model sections in the same save. The model forms support context and output limits and a **Clear model** action. Edit each permission rule list and the environment whitelist one entry per line. MCP forms show fields for the chosen transport and authentication. Saving MCP mounts triggers live reload. A banner appears when the saved mounts are pending. Use `/reload` to retry and review any failure in the settings view. Hook entries run in the displayed order. Move them up or down in their group. Stop hooks have command and timeout fields.

`/profiles` lists saved [profiles](configuration.md#profiles). Open a profile to view or edit it, choose **New profile** to create one, or confirm **Delete** to remove it. **Start Session** opens a fresh draft in the current working directory using that profile. **Choose directory…** lets you start the draft in another folder.

In multiline fields, `Enter` inserts a line break, `Tab` and `Shift+Tab` move focus between fields and buttons, and `Esc` cancels the drawer. Instructions and profile prompts accept up to 64 KiB of UTF-8. List fields use one entry per line. MCP arguments can use JSON string notation for an empty argument or an argument with embedded line breaks. A rejected save leaves the form open with the entered values and the error.

Config's Notifications preference controls alerts when Sessions finish or open a question. A focused terminal suppresses alerts for the visible Session and for Session members of the visible channel. Desktop uses the terminal's supported notification sequence or falls back to a bell. Bell always uses the terminal bell. Off disables attention notifications. The first Session snapshot after connecting establishes the baseline for reminders.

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
| `/plan` | Toggle read-only Plan mode for the current draft or Session. Toggle again to return to Auto or Ask. If Plan was entered from Bypass, toggle again to use Auto or Ask according to configuration. |
| `/rewind` | Rewind or fork from an earlier prompt |
| `/cd` | Open the working-directory picker |
| `/copy` | Copy the last completed assistant Markdown reply (without reasoning or decoration) |
| `/search` | Search text in the current chat |
| `/exit` (`/quit`) | Leave Galatea (prompts when work is running) |

Search in `Ctrl+P` or `/` for secondary commands: `back`, `rename`, `fork`, `warnings`, `stop`, `close`, `help`, `stop-host`, `answer`, `permission-mode`, plus **Hide UI** / **Show UI**, **Avatar: Display**, **Avatar: Diagnostics**, and **Avatar: Reset camera** when an avatar is configured.

Read-only Status and Alerts stay usable offline, and backend rules remain authoritative when executing any selected action.
