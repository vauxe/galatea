# Galatea guide

Galatea keeps Sessions and their work on a local host. Closing the terminal detaches the client. Reattach to see the conversation, approvals and running tasks.

## Command line

Run `galatea` for a new interactive chat. Use `-p` or `--print` for one turn with a prompt argument or UTF-8 stdin. Use `-c` to continue the most recent open root Session in the working directory, or `-r <selector>` to resume a specific Session. Both selectors work in print mode.

- `galatea list` shows Session selectors. `galatea attach [session]` opens the terminal client.
- `galatea status [--watch] [--json]` inspects a running host. `galatea host` runs it in the foreground.
- `galatea stop <session>` interrupts the current step. `galatea stop` shuts down the host and its work.
- `galatea delete <session>` deletes a Session and its descendants. Add `--force` to stop and close open Sessions first.
- `galatea backup <destination>` copies the store while the host is stopped. `galatea restore <source>` restores it into a data directory with no store.
- `galatea auth` manages ChatGPT registration. Use `auth --help` for login, consent, status, models and logout.

## Terminal controls

Press Ctrl+P for the command palette or type a slash command. Alt+P opens the model and reasoning effort picker. Shift+Tab cycles Auto, Ask and Plan in the chat composer or conversation, and selects Ask from Bypass. Inside a panel it moves focus backward.

- `/plan` toggles read-only Plan mode. `/tools` selects tools for the current Session.
- `/rewind` returns to an earlier prompt. Files and external actions keep their current state.
- `/context` shows context usage. `/compact` summarizes the conversation to free space.
- `/config` edits settings. `/reload` refreshes MCP mounts and installed Skills.
- `/editor` or Ctrl+G edits the focused draft externally. `/paste` or Ctrl+V stages a clipboard image in private chat. Ctrl+R searches prompt history. `/copy` copies the latest reply.
- `/profiles` manages root Session templates. `/channels` opens group chats and DMs.
- `/avatar` configures an optional local PMX 3D character. With the avatar active, Alt+V hides or restores the interface.

## Local files and execution

Galatea uses `~/.galatea/` by default. Set `GALATEA_HOME` to choose another absolute directory. Backend settings live in `config.json` and terminal preferences in `tui.json`. User instructions live in `AGENTS.md` and workspace notes in `memory/<workspace>/MEMORY.md`. The host uses `host.sock`, `supervisor.lock` and `supervisor.log`. Under `agent/`, `agent.sqlite` holds conversations and tasks, `channels.sqlite` holds channel state, and `sessions/<id>/` holds task outputs, attachments and saved results.

The default shell uses an offline OS sandbox with workspace write access. Linux and WSL2 use bubblewrap. macOS uses sandbox-exec. Network access requires a separate request. Deny rules apply in every mode. Ask sends actions outside its defaults to the user. Auto uses the classifier and asks the user when needed. Bypass still enforces deny rules and tool boundaries. Plan restricts the available tools.

MCP mounts expose external tools under configured server prefixes. The skill tool lists Skills and loads instructions on demand. Install a user Skill at `skills/<name>/SKILL.md`. Loading instructions grants no permissions. Configured hooks can review a root tool call, append feedback or request another turn after a reply.

Profiles in `profiles/<name>.md` supply a prompt and optional model, tools and permissions when creating a root Session. Channel members keep their own Session context. In a peer group, mention members to wake them. In a coordinated group, unaddressed human posts wake the coordinator and worker replies wake it. The coordinator answers privately and uses channel tools to post to the group.
