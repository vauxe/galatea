# Configuration and operation

This reference covers supported platforms, files, CLI commands, and configuration for the running application. See [Implementation status](status.md) for current gaps and limits.

## Platforms

Galatea supports Linux, WSL2, and macOS. Install bubblewrap on Linux and WSL2 (for example, `sudo apt install bubblewrap`); macOS uses `/usr/bin/sandbox-exec`. The host requires the [workspace write sandbox](execution.md#workspace-write-sandbox) at startup.

## Application data

Galatea stores user configuration and state in `~/.galatea`. Set `GALATEA_HOME` to an absolute path to use another directory (an empty value falls back to `~/.galatea`).

```text
config.json                  # backend configuration
tui.json                     # terminal client preferences
AGENTS.md                    # optional user instructions
memory/<workspace>/MEMORY.md # optional workspace memory
skills/<skill>/SKILL.md      # installed Skills
chatgpt/default.json         # ChatGPT registration (when used)
chatgpt/host-id
host.sock                    # private shared host socket
supervisor.lock              # exclusive host lock for this directory
supervisor.log               # background host diagnostics
agent/agent.sqlite           # Sessions, selectors, messages, tasks (SQLite WAL)
agent/store.lock
agent/sessions/<id>/         # task outputs, saved results, attachments
```

The first launch creates an empty `config.json` and a fresh store without overwriting existing data. If a store already exists without `config.json`, startup fails instead of installing defaults. Backend settings live in `config.json` here; workspaces can supply limited model defaults via [project configuration](#project-configuration).

### User and workspace instructions

Every model request begins with an instruction prefix assembled in this order:

1. Bundled runtime instructions shipped inside the binary.
2. The Session's working directory.
3. `<GALATEA_HOME>/AGENTS.md`, if present.
4. Readable workspace `AGENTS.md` files from the nearest Git root down to the working directory.
5. The workspace memory path and any loaded `MEMORY.md` notes.

A `.git` directory or file (including worktrees) marks a Git root. Galatea searches up to 128 parent directories from the working directory; without a Git root, it checks only the working directory's `AGENTS.md`. Instruction files must be valid UTF-8, are capped at 64 KiB each, and are read without following symlinks. Unreadable or skipped files are noted in the prefix.

The host freezes the prefix per Session on its first request; changes take effect on a new Session, working-directory change, full compaction, rewind, or cache eviction of an idle Session. Bundled and user instructions take intended precedence over workspace files, while actual tool authority is always enforced by [permissions](agent.md#permissions).

### Workspace memory

Galatea exposes an optional `<GALATEA_HOME>/memory/<workspace>/MEMORY.md` path in the instruction prefix. The `<workspace>` directory name combines a slug of up to 32 ASCII characters (`A-Z`, `a-z`, `0-9`, `_`, `-`) with the first 12 lowercase hex digits of the canonical working directory's SHA-256 hash, so symlinked aliases share notes while distinct directories stay separate.

Galatea loads up to 200 lines and 16 KiB of UTF-8 from a regular file (skipping symlinks and directories) and notes truncation. Default permissions allow reading this directory and ask before edits or writes.

## Commands

Run `galatea --help` for CLI usage and `galatea auth --help` for ChatGPT auth commands. Help neither initializes data nor contacts providers.

| command | behavior |
|---|---|
| `galatea` | In an interactive terminal, opens the TUI on a new chat in the background host (starting it if needed). With redirected stdin or stdout, runs a standalone in-process host for the script interface. |
| `galatea attach [session]` | Attaches the TUI to an existing Session (by selector from `galatea list`), starting the background host if needed. With redirected stdin or stdout, relays the script interface to the background host (ignoring `[session]`). |
| `galatea list` | Prints each Session's selector, state, title, and working directory, starting the background host if needed. |
| `galatea status [--watch] [--json]` | Prints live facts and the open Session tree from an already running host. |
| `galatea delete <session> [--force]` | Deletes a Session and its descendants by ID or root selector (starting the host if needed). `--force` closes and stops an open or active subtree first. |
| `galatea stop [session]` | With a Session, interrupts its current model step while keeping the Session open and background tasks running. Without a Session, stops the background host and all its work. Never starts a host. |
| `galatea host` | Runs the shared host in the foreground (reporting readiness on stderr) until `Ctrl+C`, `SIGTERM`, `SIGHUP`, `galatea stop`, or `/stop-host`. |
| `galatea backup <destination>` | Creates a consistent store backup while no host has the store open. |
| `galatea restore <source>` | Restores a backup into a data directory that has no store. |
| `galatea auth <action> [auth-file]` | Manages a ChatGPT registration: `login`, `consent`, `status`, `models`, `logout`. |

`galatea status --watch` refreshes every second on one connection until `Ctrl+C` or `SIGTERM` (clearing an interactive terminal each tick). `--json` emits one compact [status object](client.md#host-status-and-deletion) per line. The client count includes the status connection, and the Session byte total sums regular files under `agent/sessions` while skipping symlinks (erroring past 1,000,000 entries or 64 levels).

`galatea delete` removes stored messages, tasks, attachments, and task outputs while leaving workspace files and other Session trees untouched, printing the count of deleted Sessions.

### Background host

One host serves each application data directory. Background, foreground, and standalone hosts all acquire `supervisor.lock` before opening the store and run [startup recovery](agent.md#host-startup-and-recovery) on flagged Sessions.

When no shared host is running, interactive commands launch `galatea host --background`, which detaches from the terminal session, logs to `supervisor.log`, and keeps running after the terminal closes. It exits after 5 minutes with no attached clients and no running or waiting Sessions, or immediately on `galatea stop`.

Because the background host inherits its configuration and environment (including provider credentials) at startup, run `galatea stop` after changing config or credentials so the next launch starts fresh.

When leaving an interactive client with running work, `/exit` offers **Leave running** (disconnect and keep work alive) or **Stop tasks & exit** (shut down the host and all its Sessions). Running `/stop-host` also shuts down the host.

A standalone script launch fails if a host is already running for that directory; use `galatea attach` to relay script requests to the shared host instead. On script EOF, a standalone host drains accepted model steps before exiting (stopping background tasks with the process), while an attached script waits for pending replies and disconnects. Signals, broken stdout, or `quit_agent` trigger immediate shutdown.

### Shared host connections

The shared host listens at `$GALATEA_HOME/host.sock` (mode `0600` inside a `0700` directory owned by the host user). Neither the data directory nor the socket path may be a symlink, and the absolute socket path must fit within 104 UTF-8 bytes.

Startup waits until the socket accepts connections and sends the host greeting. Normal shutdown unlinks `host.sock`; after a crash, the next host holding `supervisor.lock` cleans up the stale socket.

| bound | value |
|---|---|
| attached connections | 32 |
| queued requests per connection | 8 |
| socket line size | 1 MiB |
| socket output queue | 8 MiB (including active write) |
| socket write/flush timeout | 10 seconds |
| unread standalone notifications | 4,096 |

The host refuses excess connections and disconnects slow clients that exceed the output queue or write timeout. See [Client protocol](client.md#local-access) for framing details.

## Backend configuration

`config.json` is a UTF-8 JSON object up to 1 MiB. Duplicate and unknown keys are rejected. All top-level sections (`model`, `permissions`, `mcp`, `hooks`) are optional:

```json
{}
```

With no `model` configured, the terminal client opens with a setup hint. Edit defaults in `/config` or `config.json` and open a new Session.

### Model providers

```json
{"model":{"kind":"openai","model":"your-model-id","key_env":"OPENAI_API_KEY"}}
```

| kind | credential | default endpoint |
|---|---|---|
| `anthropic` | `key_env` | `https://api.anthropic.com` |
| `openai` | `key_env` | `https://api.openai.com/v1` |
| `openai-compat` | `key_env` | `https://api.openai.com/v1` |
| `chatgpt` | `auth_file` (optional override) | `https://api.openai.com/v1` |

API keys always come from environment variables (`key_env`), never from config files. API-key providers accept `base_url` (HTTP or HTTPS without credentials, query, or fragment); `chatgpt` requires the default endpoint.

A configured provider requires `model.model`. Optional fields are `max_tokens` (default `8192`, must be less than `context_window`), `context_window` (default `128000`), and `reasoning_effort`. API adapters send `max_tokens` as the output limit; `chatgpt` omits it. Use `openai-compat` with `base_url` for third-party Chat Completions endpoints such as DeepSeek. The default Anthropic endpoint posts to `/v1/messages`; custom Anthropic base URLs should include any path prefix before `/messages`. See [Providers](providers.md) for dialect contracts.

Automatic [compaction](agent.md#context) triggers when estimated input plus `max_tokens` reaches `context_window`.

In `/config`, **Global** edits provider, model, reasoning effort, credential source, and base URL (`context_window` and `max_tokens` are edited in `config.json`). Picking a provider fills in a default model and credential variable when missing (`chatgpt` clears `key_env` and uses default `chatgpt/default.json` unless `auth_file` is set). See [Terminal client](terminal-client.md#panels-and-drawers) for `/model` and `/config` interaction.

The host validates the current `config.json` when creating a new root Session. It saves the provider profile and limits, the final model and reasoning effort, and the permission mode with that Session. Existing Sessions keep these values across application restarts. Credentials are resolved by source when the provider makes a request. MCP mounts, installed Skills, hook commands, and the host's static rules initialize at host startup.

### Permissions

```json
{
  "permissions": {
    "mode": "auto",
    "allow": ["shell(git status)", "shell(dotnet build*)"],
    "ask": ["shell(git push*)"],
    "deny": ["read(~/.ssh/**)", "edit(//etc/**)"]
  }
}
```

`mode` accepts `auto` (the default), `ask`, or `bypass`. New Sessions inherit the latest saved mode. `Shift+Tab` switches between Auto and Ask. An explicit `bind` control or user configuration selects Bypass. Rules come strictly from this file—project config cannot grant permissions. See [Agent core](agent.md#permissions) for rule matching, decision order, and mode defaults.

Choosing **Always allow** on a permission prompt atomically appends suggested rules to `permissions.allow` (refusing if `config.json` changed concurrently) and applies them immediately without restarting the host.

### Skills

At startup, Galatea scans `<GALATEA_HOME>/skills/` for directories containing UTF-8 `SKILL.md` files with YAML `name` and `description` frontmatter. The `skill` tool lists installed Skills and loads one by name (if no valid Skills exist, `skill` is omitted from the tool list). Invalid individual Skills emit startup notices; an invalid `skills/` symlink fails startup. For duplicate names, the first discovered wins. See [Execution](execution.md#skills).

### MCP mounts

```json
{
  "mcp": [
    {"prefix":"repo","command":"/absolute/server","args":["--root","/absolute/workspace"]},
    {"prefix":"remote","url":"https://example.test/mcp","auth":{"env":"REMOTE_TOKEN"}}
  ]
}
```

Each mount specifies either `command` (with optional `args`) or `url` (no embedded credentials or fragments), plus a unique `prefix` of 1–32 ASCII letters, digits, or underscores. Up to 32 mounts activate, publishing tools as `mcp__<prefix>__<server_tool>`.

- **Stdio mounts**: Require MCP revision `2025-11-25`, reject `auth`, and inherit the host environment.
- **HTTP mounts**: Negotiate Streamable HTTP with legacy SSE fallback and accept optional `auth` as `{"env": NAME}` or `{"file": "/absolute/path"}` (re-read per request, trimmed to 1–16,384 visible ASCII chars).
- **Timeouts and bounds**: Startup discovery allows 30 seconds (optional failures emit a startup notice; `required: true` aborts startup). Calls allow 120 seconds, and each stdio message or HTTP response body is capped at 4 MiB.

See [Execution](execution.md#mcp) for discovery limits, reconnection, and media handling.

### Lifecycle hooks

Declare hooks in user `config.json` under `pre_tool_use`, `post_tool_use`, or `stop`. Hooks within each list run in order:

```json
{
  "hooks": {
    "pre_tool_use": [{"matcher": "edit|write", "command": "/absolute/path/to/check-write", "timeout_ms": 5000}]
  }
}
```

Each entry requires a nonblank `command` (no NUL bytes) and optional `timeout_ms` (default `15000`, range `1`–`300000`). Tool hooks (`pre_tool_use`, `post_tool_use`) also accept an optional `matcher` of `|`-separated tool names or globs such as `edit|write` or `mcp_*`. See [Execution](execution.md#lifecycle-hooks) for payloads and exit codes.

## Project configuration

A workspace may provide `.galatea/config.json` with default model settings for new Sessions in that directory:

```json
{"model":"your-model-id","reasoning_effort":"high"}
```

Both fields are optional nonempty strings up to 256 UTF-8 bytes. The file is capped at 64 KiB, rejects duplicate or unknown fields and symlinks, and is read only from the Session's exact working directory (parents are not searched). Invalid project config refuses new Session creation. Explicit message or draft overrides win over project defaults, and existing Sessions keep their bindings.

Project files cannot select providers, credentials, tools, permissions, limits, or hooks.

## Terminal client preferences

`tui.json` stores client-local preferences—currently only the optional `avatar` object (`model` and optional `display`). It holds no credentials or backend settings. See [Terminal avatar](avatar.md) for avatar fields and live editing, and [Terminal client](terminal-client.md#panels-and-drawers) for Config scopes and the path picker.

## ChatGPT plan

Stop the host before modifying registrations, then sign in and check available models:

```sh
galatea auth login
galatea auth models
```

`auth login` opens a browser when available (or prints manual instructions over SSH), listens on `127.0.0.1` for up to 5 minutes, and verifies the signed OIDC identity token against OpenAI's JWKS before saving. Then set `{"model":{"kind":"chatgpt","model":"your-model-id"}}` in `config.json` and open a new Session. See [Providers](providers.md#chatgpt-oauth-and-credentials) for verification details.

Other auth actions: `auth status` (account, plan consent, and expiry state), `auth consent` (request plan permission), and `auth logout` (revokes the session and clears local tokens, reporting unconfirmed remote revocation). Pass an absolute registration path to manage another account (default `chatgpt/default.json`, configured via `model.auth_file`). Codex credential files are rejected.

For a remote server without a browser:

1. Run `galatea auth login` on the server.
2. On your local machine, run the printed `ssh -o ExitOnForwardFailure=yes -N -L 127.0.0.1:<port>:127.0.0.1:<port> user@server` command with matching ports.
3. Open the login URL in your local browser.
4. Stop the SSH forward once the server reports success (rerun `auth login` if the port expires or conflicts).

## Store and backup

The store uses SQLite WAL schema version 5 (see [Agent core](agent.md#store) and [Store compatibility](../AGENTS.md#store-compatibility)). Copying `agent.sqlite` alone is not a consistent backup.

- **Backup**: Stop all hosts and run `galatea backup <destination>`. Copies the database via the SQLite backup API plus all Session directories into an empty or absent destination, excluding workspace files, config, credentials, Skills, `AGENTS.md`, and memory.
- **Restore**: Run `galatea restore <source>` into a data directory with no store. Installs credential-free default `config.json` if absent (leaving an existing `config.json` untouched). Configure providers before resuming; startup recovery settles interrupted work as `Cancelled` or `Unknown`.

Inspect a closed store read-only with:

```sh
sqlite3 -readonly ~/.galatea/agent/agent.sqlite '.schema'
```

## Limits

Summary of fixed code limits (each owning document defines exact behavior):

| bound | value | owner |
|---|---|---|
| concurrent leaf tasks per host | 16 (built-ins exempt) | [Agent core](agent.md#host-configuration) |
| child agent nesting depth | 3 | [Agent core](agent.md#delegation) |
| inline tool result | 30,000 chars (saved with 2,000-char preview) | [Agent core](agent.md#loop) |
| provider SSE event | 4,194,304 UTF-16 chars | [Providers](providers.md#response-limits) |
| provider response body | 4 MiB + 512 B per output token | [Providers](providers.md#response-limits) |
| MCP tool discovery | 256 pages or 4,096 tools | [Execution](execution.md#mcp) |
| local attached clients | 32 socket connections | [Shared host connections](#shared-host-connections) |

Session budgets are checked between model steps against recorded spend (child spend counts toward its root); one in-flight step can overshoot.
