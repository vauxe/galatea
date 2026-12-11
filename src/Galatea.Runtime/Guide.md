# Galatea guide

Galatea keeps Sessions and their work on a local background host. Closing the terminal detaches the client; reattach anytime to see the conversation, open approvals, and running tasks.

## Command line

Run `galatea` to open a new interactive chat, or use `-p` / `--print` to run one turn from a prompt argument or UTF-8 stdin. Pass `-c` to continue the most recent open root Session in the working directory, or `-r <selector>` to resume a specific Session; both flags work in interactive and print modes.

- `galatea list` lists Session selectors, and `galatea attach [session]` opens the terminal client.
- `galatea status [--watch] [--json]` inspects a running host, and `galatea host` runs it in the foreground.
- `galatea stop <session>` interrupts the active step, while `galatea stop` shuts down the host and its work.
- `galatea delete <session>` removes a Session and its descendants; add `--force` to stop and close open Sessions first.
- `galatea backup <destination>` copies the store while the host is stopped, and `galatea restore <source>` restores it into a directory with no store.
- `galatea auth` manages ChatGPT registration; run `galatea auth --help` for `login`, `consent`, `status`, `models`, and `logout`.

## Terminal controls

Press `Ctrl+P` for the command palette or type `/` at the start of the composer. Press `Alt+P` to pick a model and reasoning effort. Press `Shift+Tab` in the composer or conversation to toggle between `Plan` and `Default`. From `Bypass`, the shortcut enters `Plan`. It leaves escalation unchanged. Inside panels it moves focus backward.

- **Editing and attachments**: `/editor` (`Ctrl+G`) opens the focused draft in an external editor, `/paste` (`Ctrl+V`) stages a clipboard image in private Session chat, `Ctrl+R` searches prompt history, and `/copy` copies the latest reply.
- **Session control**: `/plan` toggles read-only Plan mode, `/tools` selects tools for the current Session, `/context` inspects context usage, `/compact [focus]` summarizes the conversation, `/btw <question>` asks a one-turn side question without changing conversation history, and `/rewind` returns to an earlier prompt without reverting files or external actions.
- **Configuration and workspaces**: `/config` edits settings, `/theme [id]` (also `/palette`, `/colors`) opens the live-preview theme picker or applies a theme directly (`auto`, `dark`, `light`, or a custom theme ID), `/reload` refreshes MCP mounts, user Skills, and custom themes, `/profiles` manages root Session templates, and `/hub` (also `/resume`, `/groups`, `Alt+Left`, or bare `Left` in an empty composer) opens the Hub for Groups and Sessions. `Alt+Left`/`Alt+Right` step out and in across levels, and `Alt+Up`/`Alt+Down` cycle sibling group members or child Sessions.
- **Avatar**: `/avatar` configures an optional local PMX 3D character; when active, `Alt+V` hides or restores the UI.

## Local files and execution

Use `galatea -p --tools read,apply_patch` to inspect and change UTF-8 files without shell access. Each `apply_patch` call updates, creates, or deletes one file and returns a diff. Use `shell` for builds, tests, searches, and Git. When selected, `task_stop` appears while this Session or an open direct child has unfinished tasks.

Galatea stores data in `~/.galatea/` by default, or in the absolute directory set by `GALATEA_HOME`. Configuration lives in `config.json` and `tui.json`, optional custom VS Code color themes in `themes/<id>.json`, user instructions in `AGENTS.md`, and workspace notes in `memory/<workspace>/MEMORY.md`. Runtime state uses `host.sock`, `supervisor.lock`, and `supervisor.log`, while `agent/` holds `galatea.sqlite` (Sessions, tasks, managed worktrees, groups and wakes), and `sessions/<id>/` (task outputs, attachments, and saved results).

The default shell runs inside an offline OS sandbox with workspace write access (bubblewrap on Linux and WSL2; `sandbox-exec` on macOS), and network access requires an explicit request. Deny rules apply in every mode. `Default` permits in-scope work. `Plan` is read-only and limits the shell to offline commands. `Bypass` allows calls within deny rules and tool boundaries.

Choose escalation separately in `/config`. For actions outside the default scope, `Auto` consults the classifier and prompts when needed, `Ask` prompts directly, and `Deny` refuses without prompting. `Deny` also disables `ask_user`. Non-interactive turns omit `ask_user` and refuse calls that would require a prompt.

MCP mounts expose external tools under configured server prefixes. The `skill` tool lists available Skills and loads instructions on demand from `skills/<name>/SKILL.md` without granting permissions. Configured lifecycle hooks can review root tool calls, append feedback, or request another turn after a reply.

Load `galatea-review` for independent blind review or `galatea-race` to compare candidates from a common Git baseline. Use the Session ID returned by `agent_spawn` to send follow-ups with `agent_send`. Use `wait: true` on spawn or send to yield after the batch. Children report by peer message. Read-only and workspace-free children default to `auto_close: true`. Writers keep their checkout across turns unless you explicitly enable auto-close. Use `agent_manage` to stop, rebind, or close a direct private child. Closing a writer seals its changes for review. A zero-change checkout with no open borrowers is reclaimed automatically. Use `session_query` to inspect the worktree and shell task facts.

Run `galatea worktrees` to inspect status, owners and borrowers. Use `galatea worktrees apply <id> [--workdir <dir>] [--reclaim]` to apply a sealed candidate to a clean repository. Inspect the unstaged changes before committing. Run `galatea worktrees prune` to remove eligible clean, merged, or missing checkouts. To discard a sealed candidate's changes, use `galatea worktrees prune --id <id>` or select **Reclaim worktree…** in the Hub. Close any open borrowers first. Reclaiming keeps Session history.

In the Hub, choose **Create from preset**, select a saved team and enter its target directory. In the new Group editor, choose each member’s workspace and optional coordinator flag, enter a preset name and select **Save as preset**.

Group presets live in `groups/<name>.json`. Profiles in `profiles/<name>.md` supply a prompt along with optional model, tool, and permission defaults when creating a root Session (or prefilling an inline Group member's role prompt). Group members keep separate Session contexts. The Group composer previews the recipients before sending. Mention handles or
`@all`, or send a note. Without mentions,
a post targets the coordinator, or all eligible members in a flat Group.
Continue wakes the next eligible member. Open a member Session to inspect
its transcript, answer questions or approve tools. Use `/close` in an open member Session to cancel pending wakes and seal or reclaim its owned worktree. The Group and Session history are preserved. Post messages in the Group.
Group rosters are managed in the Group editor; any member can spawn single-level private helpers with `agent_spawn`.
