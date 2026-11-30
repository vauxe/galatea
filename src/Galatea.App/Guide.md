# Galatea guide

Galatea keeps Sessions and their work on a local background host. Closing the terminal detaches the client; reattach anytime to see the conversation, open approvals, and running tasks.

## Command line

Run `galatea` to open a new interactive chat, or use `-p` / `--print` to run one turn from a prompt argument or UTF-8 stdin. Pass `-c` to continue the most recent open root Session in the working directory, or `-r <selector>` to resume a specific Session; both flags work in interactive and print modes.

- `galatea list` lists Session selectors, and `galatea attach [session]` opens the terminal client.
- `galatea status [--watch] [--json]` inspects a running host, `galatea debug request <session> [--json]` prints a redacted next-request preview and prompt-cache audit from a running host, and `galatea host` runs it in the foreground.
- `galatea stop <session>` interrupts the active step, while `galatea stop` shuts down the host and its work.
- `galatea delete <session>` removes a Session and its descendants; add `--force` to stop and close open Sessions first.
- `galatea backup <destination>` copies the store while the host is stopped, and `galatea restore <source>` restores it into a directory with no store.
- `galatea auth` manages ChatGPT registration; run `galatea auth --help` for `login`, `consent`, `status`, `models`, and `logout`.

## Terminal controls

Press `Ctrl+P` for the command palette or type `/` at the start of the composer. Press `Alt+P` to pick a model and reasoning effort. Press `Shift+Tab` in the composer or conversation to cycle `Auto`, `Ask`, and `Plan` (or move from `Bypass` to `Ask`), and inside panels to move focus backward.

- **Editing and attachments**: `/editor` (`Ctrl+G`) opens the focused draft in an external editor, `/paste` (`Ctrl+V`) stages a clipboard image in private Session chat, `Ctrl+R` searches prompt history, and `/copy` copies the latest reply.
- **Session control**: `/plan` toggles read-only Plan mode, `/tools` selects tools for the current Session, `/context` inspects context usage, `/compact [focus]` summarizes the conversation, `/btw <question>` asks a one-turn side question without changing conversation history, and `/rewind` returns to an earlier prompt without reverting files or external actions.
- **Configuration and workspaces**: `/config` edits settings, `/reload` refreshes MCP mounts and user Skills, `/profiles` manages root Session templates, and `/workspace` (also `/resume`, `/rooms`, `Alt+Left`, or bare `Left` in an empty composer) opens the unified Workspace switcher for Rooms and Sessions. `Alt+Left`/`Alt+Right` step out and in across levels, and `Alt+Up`/`Alt+Down` cycle sibling room members or child Sessions.
- **Avatar**: `/avatar` configures an optional local PMX 3D character; when active, `Alt+V` hides or restores the UI.

## Local files and execution

Galatea stores data in `~/.galatea/` by default, or in the absolute directory set by `GALATEA_HOME`. Configuration lives in `config.json` and `tui.json`, user instructions in `AGENTS.md`, and workspace notes in `memory/<workspace>/MEMORY.md`. Runtime state uses `host.sock`, `supervisor.lock`, and `supervisor.log`, while `agent/` holds `agent.sqlite` (conversations and tasks), `channels.sqlite` (room timelines, memberships, deliveries, and Session profile bindings), and `sessions/<id>/` (task outputs, attachments, and saved results).

The default shell runs inside an offline OS sandbox with workspace write access (bubblewrap on Linux and WSL2; `sandbox-exec` on macOS), and network access requires an explicit request. Deny rules apply in every mode: `Ask` prompts for actions outside its defaults, `Auto` runs the classifier and prompts when needed, `Bypass` allows calls within deny rules and tool boundaries, and `Plan` restricts the available tools and blocks edits and network shell calls.

MCP mounts expose external tools under configured server prefixes. The `skill` tool lists available Skills and loads instructions on demand from `skills/<name>/SKILL.md` without granting permissions. Configured lifecycle hooks can review root tool calls, append feedback, or request another turn after a reply.

Profiles in `profiles/<name>.md` supply a prompt along with optional model, tool, and permission defaults when creating a root Session (or prefilling an inline Room member's role prompt). Room members keep separate Session contexts and working-directory sandboxes: **Mention** rooms (technical roundtables) wake eligible `@handle`/`@all` targets on `Auto` posts or explicit `room_send` calls and record notes otherwise, while **Banter** rooms (roleplay lounges) run 1–2 characters sequentially in natural script format and support `Continue` to let them keep bantering.
