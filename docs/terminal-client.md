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
| `Alt+V` | Hide or show the UI over an active avatar (on macOS terminals without Option-as-Meta, standalone `Option+V` / `√` also toggles when an avatar backdrop is active or UI is hidden; bracketed paste stays literal) |
| `m` / `M` | Cycle and save the avatar display while the UI is hidden. Both stages cycle through `chars`, `pixel`, and `braille`. PMX adds a preferred image protocol when available or explicitly selected. |
| `c` / `C` | Toggle and save `color` or `mono` on either hidden stage. The hint bar shows save errors. |
| `Tab` (UI hidden) | Cycle PMX camera framing or save the next healthy 2D companion pack |
| `Esc` | Dismiss menus, cancel inline edits, clear filters, dismiss `/` completion, interrupt running work, leave idle Shell mode, or (double-press when empty and idle) rewind/edit a prior prompt |
| `Ctrl+C` | Inside menus, match `Esc` filter/edit/back behavior; in the composer, interrupt running work, clear draft text (undoable) and pending images, or exit an empty eligible composer |
| `Ctrl+D` | Exit from an empty focused chat composer (asking if work is running); otherwise delete forward |
| `Tab` | Complete selected `/` command or `@` path, or move to the next control |
| `Up`, `Down` | Navigate command lists, panel rows, or prompt history from an empty composer |
| `Left`, `Right` | Expand/collapse Session children and filesystem trees, cycle Config options, move across action buttons, move the editor cursor, or (bare `Left` in an empty chat composer with no panel or selection) step back to the parent Group/Session or open Hub |
| `Alt+Left`, `Alt+Right` | Spatial step out/in (from member or child Session back to Group/parent, from Group or Session into Hub, from Hub into the selected item, or from a Group into a member Session) while preserving non-empty drafts; Go Back/Forward inside the path picker (`Alt+[`, `Alt+]`) |
| `Alt+Up`, `Alt+Down` | Cycle directly through the active Group's members in roster order or through sibling child Sessions without opening Hub |
| `Ctrl+Left`, `Ctrl+Right`, `Alt+B`, `Alt+F` | Move by word in an editor (`Alt+B` / `Alt+F` also covers default macOS `Option+Left` / `Option+Right`) |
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

Drag across visible text to select it and copy on release; while dragging in the conversation transcript, use the mouse wheel to scroll and extend the selection across viewports. A stationary release activates a button, link, collapsible block, or list row. Double-click a word to copy it. Readers and text editors select from their source, and the PMX stage keeps its camera gestures. Frame selection copies displayed text, skips decorative borders, rules, and avatar artwork, and rejoins soft-wrapped lines. The highlight skips end-of-line padding and the margin before a wrapped continuation. The frame highlight clears on the next key or mouse press, resize, focus loss, or surface change.

Use **[Copy selection]** in the footer or panel when you select text with the keyboard or want to copy the same reader or editor selection again. A successful explicit reader copy clears that selection. Editor selections remain available for another copy. Failed delivery preserves the selection, and **[Retry copy]** resends the captured frame text if the clipboard is busy or delivery fails.

Over SSH or Mosh, `/copy`, selections, code-block buttons, item menus, and Alerts draft copies send text back to the originating terminal through OSC 52. The footer shows **Copy request sent to terminal.** after the client writes the request, and a successful local clipboard helper shows **Copied.** Completed confirmation notices dismiss automatically after 2.5 seconds or on the next keypress. The receiving terminal decides whether to update its clipboard. See [External editor and clipboard helpers](configuration.md#external-editor-and-clipboard-helpers) for routing, size limits, and tmux setup.

### Image attachments

In private Session chat, press `Ctrl+V` or use `/paste` after copying a bitmap, a single image file from your file manager, or its path as plain text. The client stages a private temporary copy. It accepts PNG, JPEG, GIF, and WebP up to 20 MiB each, and checks a copied file's extension against its image signature.

Up to eight images can wait in a draft. Each image has a removable pill above the composer. `Enter` can send an image by itself. Shell drafts and Channel posts accept text.

Refused and unconfirmed messages retain their pending images for recovery alongside the text. The native attachment passes through the host's [message protocol](client.md#messages). Bracketed paste continues to insert literal text.

### Avatar overlay

The [avatar](avatar.md#interaction) fills supported viewports behind the UI. Drag or scroll on the empty landing screen to move the PMX camera. Enter viewing mode with `Alt+V` or **Alt+V Hide UI**. Press `Esc` or `Alt+V`, or click **Esc show UI**, to return to the same draft and controls. The hidden stage consumes composer and palette input. Display, color, 2D character switching, and PMX framing have individual controls along the bottom.

### Layout and status bars

The transcript fills the work pane in one column. A compact strip above it links **[Hub]** plus the parent link and active (`Running` or `Waiting`) direct child Sessions (displaying each child's delegated task summary) or Group members (marking the Coordinator when assigned), at every width where the conversation is visible. Completed or idle children stay in **Hub**. Click entries to follow them. **[Hub]** opens the unified Groups and Sessions browser, and **[Manage]** opens the Group editor directly from an active Group.

The top rule, `horizon`, shows the model, reasoning effort, context usage, and current Session or connection alerts. Click the model button to open its picker, or click the percentage/token readout to open Context (the progress bar itself is visual only). **↓ N new lines · End** returns to the latest output and refocuses the composer when no selection or panel is active, prefixing a spinner when work is running while scrolled up. Scrolling back to the bottom of the transcript also returns focus to the composer. When the active private Session has a non-empty [`todo`](agent.md#todo-checklist) list, a compact strip sits immediately above `horizon` (taking zero rows when empty or cleared). Collapsed, it occupies one row with the done count and active, blocked, skipped, and pending status summary; click it or press `Enter` on the strip to expand up to eight scrollable rows. The strip collapses automatically on Session switch or clear, hides while trays, docks, or panels are open, and yields height first to keep at least four transcript rows visible.

The prompt glyph shows the input mode (`❯` for chat, `!` for shell) and shares its semantic color with the bottom-left permission mode label in `datum` (`auto`, `ask`, `plan`, `bypass`). Type ahead during execution to steer the active Session; `Ctrl+U` deletes to line start and deletes the preceding line break when at column 0. Click **Send** or **Run** to submit and **Stop** to interrupt when available. The bottom rule, `datum`, shows the colored permission mode, directory, shortcuts, and live notices (with folder text yielding first on narrow widths so the mode label stays visible). Click the directory to open its picker, the permission label to cycle eligible modes, and **? keys** to open the scrollable shortcut tray. Notice text and notice action buttons have separate hit areas.

User messages render with a non-selectable magenta left bar (`▐ `) and thin horizontal rules above and below without opaque cards, keeping optional avatars visible behind the transcript. When scrolled up (`not Follow`), a transparent sticky row at the top of the transcript displays the nearest preceding user prompt; clicking it jumps to that prompt (allowing turn-by-turn upward jumps), and it hides automatically while following live output. Conversation prose loads in full automatically. Read-only tool runs fold into semantic trees, and reasoning and tool blocks render as independent blocks separated by a blank row with a non-selectable `┆ ` rail on body lines only. Each collapsed block defaults to a 1-line clipped header plus up to three lines of tail preview (showing an inline spinner on the active block header while running, without collapsing on completion or auto-expanding on error). Hovering any row of a block highlights its header, icon, `┆ ` rail, and collapsed preview text together; clicking anywhere on the header or stationary body (outside links and **Copy** buttons) toggles full expansion. Expanding a tool block switches to an unclipped action/status header and displays formatted full arguments followed by full output and diff, fetching chunked fields independently on demand. Code-block **Copy** preserves source text without gutters, soft wraps, or tree decoration.

### Panels and drawers

Standard Sheets use a fixed viewport share, a one-row embedded title or filter rule, bounded columns, and a pinned bottom keybar with the live scroll range when needed. Compact Docks keep more transcript visible and shrink to their content. Both trap focus and provide a focusable scroll body. The keybar offers **Esc Close**, **Esc Back**, or **Esc Clear filter** for the current Escape action. Click the **/ filter** or **/ search** hint to focus an inline filter. Covering a panel preserves its state and focus.

- **Status (`/status`)** independently refreshes host metrics, active Sessions, and tasks. Select a Session or task to inspect it. Cached Session facts remain readable offline. Status can copy the full directory, Session ID, and model ID.
- **Context (`/context`)** independently shows a segmented input-usage bar, reserved output, category estimates, cumulative spend, cache audit, and largest consumers. Breakdown and Session spend stack vertically. Use **Compact** (`c`) or **Tools** (`t`) when eligible. See [Context breakdown](agent.md#context-breakdown).
- **Config (`/config`)** opens on a single scrollable grouped list (**Session**, **Setup** when connected, **Providers & extensions**, and **Client**). `/` filters across all settings and descriptions in the top rule. Choice rows step inline with `Left`, `Right`, `Space`, or clicking **‹** / **›**; pressing `Enter` or clicking the value opens a compact `ChoicePicker` dock (or a 0–100 integer editor for **Backdrop dim**), where `Esc` cancels with no writes. **Permission mode** steps the active draft or Session inline, while its `ChoicePicker` adds an unchecked **Also save as default for new chats** toggle. **Providers**, **MCP mounts**, and **Lifecycle hooks** open compact collection lists. In **Providers**, select a saved provider or a [starter preset](configuration.md#setup-wizard) under **+ Add provider** to open its form. ChatGPT provider forms offer **Manage ChatGPT sign-in** (for unchanged saved providers) or **Save and sign in** (for new or edited providers, launching Setup's browser OAuth flow only after a confirmed save) and return to **Providers** with refreshed readiness and an optional **Choose model…** action while preserving the active Session and default model bindings. `/avatar` opens Config focused on **Avatar model**. `Subpage` rows open covered views, `ReadOnly` rows remain muted, and Token budget uses a compact covered editor. See [Configuration](configuration.md#backend-configuration) for settings ownership.
- **Setup wizard (`/setup`, `galatea setup`)** opens the four-step onboarding flow (Awakening & 2D Companion Roster, Provider, Credential, and Model & launch) automatically once per unconfigured launch (press `Esc` at the first available step to skip to the Landing Canvas), as well as from empty-composer `Enter`, Config **Setup**, or an empty `/model` picker. Step 1 prompts before downloading the eight pinned `companions-v1` release packs in up to four parallel streams (unlocking tiles progressively with an aggregated progress bar and `Esc` cancellation) and renders an interactive silhouette roster (`3×3` grid with **Other / Custom** at center on ≥ 60×26, `1×9` vertical slices at ≥ 180×14, or a compact list on shorter terminals) where mouse hover or arrow keys light up each silhouette in full color and `m` cycles `chars`/`pixel`/`braille` live across the wall. Picking a character pre-fills its matching provider, official `base_url`, and starter model. With 2D companions enabled, the stage previews the highlighted provider’s installed character as you move through Step 2. Continuing saves a different matched character if you pinned one in Step 1. At 26 rows or more, the preview sits above a centered card when the terminal has fewer than 76 columns or fewer columns than twice its row count. Other terminals with at least 76 columns show the preview beside the card. Both layouts split the space evenly when possible. The lower form keeps at least 16 rows. In landscape the form keeps 54 columns when that leaves at least 26 for the preview. Resizing preserves focus and draft input. All API-key presets show **Base URL** below the provider list. For Qwen, Kimi, and GLM, **Region** switches between China and International, and you can also type a custom URL. Anthropic and OpenAI show their default URL as a placeholder, and ChatGPT shows its browser sign-in method. `Esc` steps back, as does `Alt+Left` on a list or button. In an editor, `Alt+Left` moves one word left. `Ctrl+C` exits from any editable step. During downloads, `Esc` and `Ctrl+C` cancel active transfers. Editable inputs render in bordered tinted wells with secondary-accent focus borders, and expanding the custom provider options focuses the provider name input immediately. Setup saves pasted keys to a private local file. You can keep or replace an existing file or environment key. Configure environment variables under **Providers** in `/config` or in `config.json`. Masked API-key inputs render `•` and block frame copy, editor copy, undo recovery, and `Ctrl+G`. During ChatGPT sign-in, Step 3 keeps the companion live and shows the sign-in link and, on SSH or headless Linux, the forwarding command. Drag across either to copy the selected text on release, or double-click to copy the whole value across wrapped lines. On every step, the wizard confirms successful copies in its accent color with **✓ Copied.** for local delivery or **✓ Sent to terminal clipboard.** for a terminal request. An active setup error takes precedence. The link also opens directly in terminals that support OSC 8. Press `Esc` or select **Cancel sign-in** to cancel. Manage multi-account `auth_file` paths under **Providers** in `/config` or in `config.json`. The CLI prints its sign-in prompts to stderr. Finishing setup pre-warms the full-screen `Proud`/`Sparkle` backdrop and focuses the composer with lightweight starter cues (`@`, `/`, `Alt+V`, and a clickable starter prompt that fills the draft for review and clears on typing). See [Setup wizard](configuration.md#setup-wizard).
- **Tools (`/tools`)** opens on the capabilities checklist for both existing Sessions and unbound drafts. Rows show selection state, tool name, source badge, and description, with a wrapped scrollable detail pane for the highlighted entry. `Space` or `Enter` toggles, `/` activates the top-rule filter across tool name, description, and source, `Enter` in the filter refreshes from the host, `r` refreshes, and `m` loads another page when available.
- **Select model (`/model`)** shares one unified picker across `/model`, `Alt+P`, and Config **Model**. It groups models by provider, offers **Custom model…**, **Model limits & advanced…**, or **Setup wizard…** when no provider exists, and includes **Also save as default for new chats** (checked by default). The picker displays local items immediately, queries each highlighted provider on demand, and caches each reply even if you have highlighted another provider. It marks bound models absent from the remote list and offers manual entry after a discovery error. Selecting a named provider reloads its current configuration for the Session. Press `/` to filter by ID or display name, `Esc` to clear the filter, and `R` outside a text editor to refresh the highlighted provider. The **Reasoning effort** row below the save checkbox shows the highlighted model’s real level. Use `←` or `→` on the list or the effort control to cycle tiers. Clicking the effort control or pressing `Space` on it advances one tier. Press `Enter` on either control to apply the highlighted model and effort. Step 4 and the picker hide the control for models without known tiers. In Config, unsupported models show **Not supported**. For unknown models, select the effort row to edit the current Session or draft. A blank value clears its effort. If a model stops offering the bound tier, Config marks it as unsupported and offers the current tiers. When checked, `Enter` applies to the Session or draft first and then saves the global default; if only the default save fails, the applied binding stays and a section-scoped partial-success notice explains the failure. **Classifier model** remains a separate Config subpage.
- **Hub (`/hub`, `/resume`, `/groups`, `Alt+Left`, or bare `Left` in an empty composer)** opens one unified grouped list with non-selectable **Groups** (top) and **Sessions** (bottom) headers and a single `/` top-rule filter searching paginated Group summaries alongside paginated Sessions. **Groups** offers starter entries, saved `GroupPreset` templates (pick a preset and target directory to create the team atomically), `Enter`/`Alt+Right` to open, and `n` to create a new Group (managing, saving as preset, and deleting—including a warning when open members own active worktrees—live inside the Group editor). The **Sessions** section keeps parent-child tree navigation (`Left`/`Right` collapse/expand, `Enter`/`Alt+Right` open, `c` close open Session and descendants confirmation, `d` delete/force-delete confirmation, `m` apply owned `sealed` worktree to clean parent repository confirmation, `r` reclaim worktree checkout confirmation on `sealed` or `reclaim_pending` owned checkouts without deleting Session history, `a` attention destination, `f` follow up closed child in parent, and **More** pagination handing focus to the first newly loaded row), showing Worktree status (`active`, `sealed`, `reclaimed`, etc.) and diff summaries when present.
- **Search (`/search`)** uses a one-row conversation query. `Enter` searches, and `Up`/`Down` plus `Enter` open retained results.
- **Alerts (`/warnings`)** retains restore, copy, reconnect, and retry actions for recovered drafts. Use `Tab` to choose an action and `Enter` to run it.
- **Item, Diagnostics, and Call** inspect retained content in bounded columns. Item lists actions with `Up`/`Down` and `Enter`. Diagnostics and Call scroll with arrows and return with `Esc`.

Approval and question docks show numbered choices and a compact one-row custom answer field. Approval subjects appear once in the amber top rule. On an approval choice list, keys `1` through `9` confirm the corresponding option immediately. Digits typed in the answer field stay text. Submit a custom answer with `Enter` or **Submit**. `Esc` dismisses the dock without answering.

Rewind dims later transcript turns, shows a chronological prompt list (oldest at the top, newest selected at the bottom), and scrolls the conversation behind the dock live to each selected prompt as you move through the list or load older turns. Cancelling with `Esc` (or switching conversations before committing) restores the prior scroll position. `Enter` rewinds. **Fork** (`f`) forks before the selected prompt, and **Older** (`l`) loads more turns when available. Rename uses a one-row title field with `Enter` or `Ctrl+S` to save. Close and Leave use compact confirmations. The side-question dock (`/btw <question>`) shows its streamed answer outside shared history and closes with `Esc`.

### Groups

Open **Groups** from `/hub`, `/groups`, `Alt+Left`, or bare `Left` on an empty composer. Groups unify multi-agent collaboration under one flat editor with optional **Coordinator** designation, per-post parallel or serial delivery, and reusable JSON **Group presets**.

- **Single-screen Group editor**: Creating and managing share one flat Standard Sheet seeded from a saved JSON `GroupPreset` or blank as a single draft. Selecting an inline member expands its handle, `Coordinator` toggle, role/persona prompt, `Workspace` (`none`, `dir_ro`, `dir_rw`, or `worktree`), directory picker (hidden when `none`), and optional `/profiles` prefill; **Add existing session** picks an open, idle, ungrouped root directly on the same flow. Manage also supports promoting or clearing the Group's Coordinator, saving the Group as a `GroupPreset` (refused if any member is a borrowed read-only worktree), and delete confirmation. `Ctrl+S` creates and opens the Group immediately or saves edits.
- **Active Group cockpit and member inspection**: The 80×24-safe top strip allocates **[Hub]** and **[Manage]** first, then lists member status badges (marking the Coordinator, waiting approvals `▲`, and active work `●`), collapsing overflow into clickable `+N` (annotated `+N (!K)` when approvals are hidden). Clicking a member opens its Session for full tool/diff inspection, permission approvals, `ask_user` replies, `/close` (which cancels pending Group wakes and seals or auto-reclaims any owned worktree without leaving the Group), and interruption—direct private chat and `/btw` are disabled while the Session belongs to a Group, with a banner and quick return (`Alt+Left` or `/back`) back to the Group preserving drafts and scroll anchors. `Alt+Up`/`Alt+Down` cycle Group members in roster order.
- **Explicit target preview, parallel/serial delivery, and approvals**: Type `@` to complete Group members or workspace paths. The Group timeline displays committed messages alongside live streaming `group_delta` replies. Before you press `Enter`, the Group composer previews the exact resolved recipients (`→ @coordinator`, `→ @all (N)`, `→ @handle…`, or `→ note`) along with the active delivery order (`parallel` or `serial`), offers a one-shot **Send note** action (`note_only`), and provides **[Continue]** in any non-archived Group to wake the next eligible speaker without posting a user message. Pending member approvals surface as a non-focus-stealing compact indicator (`▲ N pending`) until clicked or opened via `/answer`; inside the unified Compact Dock (`@review · 1/2`), `Left`/`Right` switches waiting members on the choice list while preserving cursor movement in text inputs, and drafts stay isolated per `(SessionId, QuestionId)`.

See [Groups in the client protocol](client.md#groups) for wire operations, presets, explicit dispatch, and persistence.

### Configuration and profile forms

Config marks choices as `‹ value ›`. Use `Left`, `Right`, or `Space` (or click **‹** / **›**) to step inline, or press `Enter` (or click the value) to open the `ChoicePicker` dock (or exact percentage editor for **Backdrop dim**). Rows marked with a trailing `›` open a subpage with `Enter`. The footer shows the selected row's action or marks it read-only. **Avatar color** follows **Avatar display** when a PMX model is configured. For image-based **Avatar display** choices over SSH/Mosh or in tmux/screen, it shows the transport warning. For active 2D **Companion** and **Companion display** choices over SSH/Mosh or in tmux/screen, it suggests lower-bandwidth options.

Config forms edit providers, model limits, classifier model, permissions, shell environment, MCP mounts, and lifecycle hooks. Provider renames update both model sections in the same save, model and classifier forms configure context/output limits, provider-linked **Reasoning summary** choices (`Default` omits the field; incompatible choices reset when switching providers), and **Clear model**, and permission rules and environment allowlists take one entry per line. MCP forms show fields for the selected transport and authentication and trigger live reload on save (if activation fails, a pending banner stays visible so you can review the notice and retry with `/reload`). Hook entries run in display order and can be reordered within each group; stop hooks configure a command and timeout.

`/profiles` opens on the saved [profile](configuration.md#profiles) list, even while empty or loading. `Enter` edits, `n` creates, `s` starts a Session draft in the current directory, `w` chooses another folder, and `d` opens deletion confirmation. `/` or `Up` from the first row activates the inline top-rule name filter. `Enter` or `Down` returns to the filtered list. The first `Esc` clears an active filter and returns to the list; the next closes the sheet. **New profile** remains available with the mouse or `Tab`. Delete confirmation focuses **Cancel** first. `Tab` switches buttons and `Enter` runs the focused action.

Press `Ctrl+S` from any control in an editable Config, profile, or setup wizard form to advance or save. In single-line text and path fields, `Enter` also submits.

Scalar fields occupy one row. Multiline wells show at least five rows when space allows. Across forms, filters, dialogs, and inspectors, read-only keys render muted and dim, read-only values render in the foreground or status tone without an input well, and editable text inputs use an accent prompt on a tinted input surface (retaining the native background in 16-color mode or under `auto` when the terminal does not report its background). In multiline fields, `Enter` inserts a line break, `Tab` and `Shift+Tab` move focus between controls, and `Esc` cancels the drawer. Instructions and profile prompts allow up to 64 KiB of UTF-8, list fields use one entry per line, and MCP arguments accept JSON string notation for empty values or embedded line breaks. Rejected saves keep the form open with your values and the error message.

The **Notifications** preference in Config controls attention alerts when Sessions finish or open a prompt. A focused terminal suppresses attention alerts; unfocused terminals emit them when a Session finishes or opens a prompt. Focus reports affect these alerts independently of [character activity](avatar.md#idle-sleep-and-expressions). `desktop` emits the terminal's supported notification sequence (falling back to a bell), `bell` always rings the terminal bell, and `off` disables notifications. The initial Session snapshot on connect sets the baseline so pre-existing prompts do not re-alert.

The **Client** section also contains **Theme** (`Auto` by default, built-in `Dark` and `Light`, plus any custom VS Code themes discovered in `<GALATEA_HOME>/themes/`), **Backdrop dim** (`0`–`100`, default `60`), **Companion**, **Companion display**, **Companion color**, and **Companion emotes**. `Auto` adapts to the terminal's reported background while keeping the native canvas; `Dark`, `Light`, and custom themes paint their own canvas and surfaces in 256-color and true-color terminals (updating the terminal cursor color with OSC 12 and restoring it with OSC 112 on exit or external-editor suspend) and fall back to native ANSI roles in 16-color mode. Moving through the Theme picker (opened from `/theme`, `Ctrl+P`, or Config) previews each theme live, and `Esc` restores the saved theme without writing `tui.json`. Missing custom theme files render as `Auto` and appear as `<id> (missing)` in Config. Display selects `chars` (default), `pixel`, or `braille`. Color selects `color` (default) or `mono` for any display. Config and the hidden-stage shortcuts share the saved preferences. With a PMX model configured, **Companion** is read-only and shows `inactive (3D set)`. Clearing **Avatar model** restores the saved companion choices. The display, color, and emote rows are hidden while PMX is configured or **Companion** is `off`. See [2D companion setup](avatar.md#use-a-2d-companion) for packs, model matching, and viewport limits.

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

Type `/` at composer start to open a borderless, flush Inline Tray containing slash commands only. Equal match scores sort alphabetically. Inapplicable commands stay hidden until searched, then show muted reasons. `Ctrl+P` opens the centered Omni-Palette for commands, Sessions, models, rooms, profiles, avatar, and recovery actions. `?` opens a separate inline shortcut tray below the composer. Root commands:

| command | action |
|---|---|
| `/clear` (`/new`) | Start a new chat in the launch directory (keeps existing chats running) |
| `/hub` | Open the unified Hub switcher for Groups and Sessions |
| `/resume` (`/sessions`) | Open Hub focused on Sessions |
| `/groups` | Open Hub focused on Groups |
| `/model` | Switch model and reasoning effort |
| `/setup` | Configure a provider and model |
| `/config` (`/settings`) | Edit Session, defaults, extensions, and client settings |
| `/theme` (`/palette`, `/colors`) | Open the live-preview Theme picker, or apply a theme directly with `/theme <id>` |
| `/reload` | Reload MCP servers, Skills, and custom themes from application data |
| `/profiles` | Manage role templates and start a draft from one |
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
