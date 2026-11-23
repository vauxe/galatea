# Configuration and operation

This reference describes the running application's commands, paths, and configuration.
[Implementation status](status.md) records work still required by the design.

## Platforms

Galatea supports Linux, WSL2, and macOS. Install bubblewrap on Linux and WSL2 (for example, `sudo apt install bubblewrap`). macOS uses `/usr/bin/sandbox-exec`.
The backend requires the [workspace write sandbox](execution.md#workspace-write-sandbox) at startup.

## Application data

Galatea keeps configuration and state in `~/.galatea`, where `~` is the user profile directory.
Set `GALATEA_HOME` to an absolute path to use another directory; an empty value selects the default.
The directory is independent of the working directory. The backend reads configuration only from `config.json` here.

```text
config.json               # backend configuration
tui.json                  # terminal client preferences
AGENTS.md                 # optional user instructions
memory/<workspace>/MEMORY.md # optional workspace memory
skills/<skill>/SKILL.md
chatgpt/default.json      # ChatGPT registration (when used)
chatgpt/host-id
host.sock                 # private shared host socket
supervisor.lock           # held by the only host for this directory
supervisor.log            # detached host diagnostics
agent/agent.sqlite        # Sessions, selectors, messages, tasks (SQLite WAL)
agent/store.lock
agent/sessions/<id>/      # task output, saved results, attachments
```

First launch installs an empty `config.json` and creates a fresh store; existing data is preserved.
If a store exists without `config.json`, startup fails instead of installing defaults.
Bundled agent instructions ship inside the application.

### User and workspace instructions

Every model request starts with an instruction prefix, in this order:

1. the bundled instructions;
2. the working directory;
3. `AGENTS.md` in the application data directory, when present;
4. readable workspace `AGENTS.md` files from the nearest Git root down to the Session's working directory;
5. the workspace memory path and any loaded notes.

A directory or file named `.git` identifies a Git root, including a worktree. Galatea checks up to 128 directories, beginning at the Session's working directory. If it finds no marker, it checks only the working directory's `AGENTS.md`.
Instruction files must be valid UTF-8, are read without following a final link, and are limited to 64 KiB each. The instruction prefix reports skipped or unreadable files.
The host freezes the prefix separately for each Session. A new Session, a working directory change, a successful full Summary, a rewind, or eviction of an idle Session's snapshot picks up edits.

Automatic loading treats readable workspace files as project guidance; read permission does not make their content trustworthy.
Bundled rules and explicit user instructions take precedence. This precedence describes intended model behavior; it does not enforce it.
Permissions are enforced independently of what the model reads; see [Agent core](agent.md#permissions).

### Workspace memory

Galatea includes the path of an optional `MEMORY.md` under `<GALATEA_HOME>/memory/` in the instruction prefix.
The directory name combines a slug of up to 32 ASCII letters, digits, underscores, or hyphens with the first 12 lowercase hex digits of a SHA-256 hash of the canonical working directory.
Working directory aliases share notes, and distinct canonical directories have different memory paths.
Galatea reads up to 200 lines and 16 KiB of UTF-8 from a regular memory file and reports truncation. It skips symbolic links and directories.
Default mode allows reads in that workspace's memory directory and asks before edits and writes.

## Commands

Run `galatea --help` for commands and `galatea auth --help` for authentication actions. Help does not initialize data or contact a provider.

| command | behavior |
|---|---|
| `galatea` | In an interactive terminal, open the terminal client on a new conversation in the background host, starting the host when none runs. Leaving keeps the host and its work running. With redirected input or output, run a headless host in this process for the script interface; see below. |
| `galatea attach [session]` | Open the terminal client on an existing Session, named by the selector that `galatea list` prints, starting the background host when needed. With redirected input or output, relay the script interface to the background host. |
| `galatea list` | Print each Session's selector, state, title, and working directory, one per line, starting the background host when needed. |
| `galatea status [--watch] [--json]` | Read the running host's facts and open Session tree. Requires an existing host. |
| `galatea delete <session> [--force]` | Delete a Session and its descendants by ID or root selector, starting the host when needed. Use `--force` to close and stop an open or active subtree first. |
| `galatea stop [session]` | Stop a Session's running work, or without a Session, stop the background host and all its work. It never starts a host. |
| `galatea host` | Run the host in this terminal instead of the background until Ctrl+C or **Stop background host**. It reports readiness on stderr. |
| `galatea backup <destination>` | Back up the store while no host has it open. |
| `galatea restore <source>` | Restore a backup into a new application data directory. |
| `galatea auth <action> [auth-file]` | Manage a ChatGPT registration: `login`, `consent`, `status`, `models`, `logout`. |

With `--watch`, `galatea status` refreshes once per second on the same connection. Ctrl+C or SIGTERM ends the watch successfully. The human view clears an interactive terminal on each refresh. `--json` prints one compact [status object](client.md#host-status-and-deletion) per line and supports redirected output. The client count includes the status connection. The Session byte count sums regular files under `agent/sessions` and skips symbolic links. A scan that exceeds one million entries or 64 levels reports an error.

`galatea delete` removes saved conversation history, tasks, attachments, and task files. It leaves workspace files and other Session trees intact. The confirmation gives the number of deleted Sessions. `galatea stop <session>` interrupts work while keeping the Session open.

### Background host

One host serves each application data directory. The background host, foreground `galatea host`, and headless script host all acquire `supervisor.lock` before opening the store.
At startup the host recovers only Sessions flagged for recovery. See [Agent core](agent.md#host-startup-and-recovery).
A launch that finds no shared host starts `galatea host --background`, which leaves the terminal's session, writes diagnostics to `supervisor.log`, and keeps running after the terminal closes.
It exits after five minutes with no attached client and no running or waiting Session. `galatea stop` stops it at once.
The background host takes its environment, including provider credentials, from the command that started it. Run `galatea stop` after changing credentials or configuration; the next launch starts a fresh host.

When an interactive client leaves while Sessions are running, it asks whether to keep that work running in the background or stop it first. **Stop background host** stops the host and all its Sessions.

Use `galatea attach` to send script requests to an existing shared host. A standalone launch fails if the directory already has a host.

After script EOF, a headless host waits for accepted model steps to finish and exits; background tasks end with the process.
A signal, a broken output pipe, or Quit starts shutdown. Attached script EOF waits for pending responses, then disconnects.

Startup fixes configuration and credential sources. Restart the host after changing configuration or the launch environment.

### Shared host connections

A shared host listens at `$GALATEA_HOME/host.sock`. The data directory is owned by the host user at mode `0700`, and the socket is mode `0600`.
Choose a data directory whose absolute socket path fits within 104 UTF-8 bytes. The data directory and socket entries must be direct paths.
Startup waits for the socket to accept connections. The client then reads the host greeting before using the connection.
The supervisor unlinks its socket on normal shutdown. After a crash, only the next host holding the supervisor lock removes the stale socket.

| bound | value |
|---|---|
| attached connections | 32 |
| waiting requests per connection | 8 |
| socket line size | 1 MiB |
| socket output queue | 8 MiB, including the current write |
| socket output write or flush | 10 seconds |
| unread standalone notifications | 4,096 |

An attached client sends requests and receives replies and live notifications on the same connection. The host closes excess connections and disconnects clients that exceed the output queue or write limit.
See [Client protocol](client.md#local-access) for framing and request handling.

## Backend configuration

`config.json` is a UTF-8 JSON object of at most 1 MiB. Duplicate and unknown fields are refused.
`model`, `permissions`, `mcp`, and `hooks` are optional.
Configuration holds only facts that differ between users and deployments; protective bounds are fixed in code.
The terminal client's Config tab edits saved defaults and reports when the backend needs a restart.

```json
{}
```

With no model configured, the client opens with a setup hint. Set a provider in `/config` or edit `config.json`, then restart the host.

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

API keys come only from the named environment variable; configuration never holds raw credentials.
For API-key providers, `base_url` overrides the endpoint; it must be HTTP(S) without credentials, query, or fragment. `chatgpt` requires the default endpoint.
A configured provider requires `model.model`. Optional fields are `max_tokens` (default 8,192), `context_window` (default 128,000), and `reasoning_effort`.
`max_tokens` must be less than `context_window`. API adapters send it as the dialect's output limit; `chatgpt` sends none.
For a Chat Completions endpoint such as DeepSeek, select `openai-compat` and set the endpoint in `base_url`. The default Anthropic endpoint sends requests to `/v1/messages`. A custom Anthropic base URL includes any path prefix before `/messages`.
[Providers](providers.md) defines each dialect's transport and request rules.

Automatic [compaction](agent.md#context) starts when the estimated request plus `max_tokens` reaches `context_window`. A client can request a full Summary at any time.

In Config, **Global** shows the provider, model, reasoning effort, credential source, and base URL. Choosing a provider fills in a model and its credential source when those fields are missing. **API key variable** gives way to **Auth file** when `chatgpt` is selected. Edit `context_window` and `max_tokens` directly in `config.json`.

The terminal command `/model` applies the chosen model and reasoning effort to the current Session or draft. A started Session needs a host connection to update its binding. When the client is connected and holds a versioned settings snapshot, Enter also saves both defaults to `config.json` if no default save is pending. The host reads saved defaults on restart. Existing project overrides still apply.

### Permissions

```json
{
  "permissions": {
    "mode": "acceptEdits",
    "allow": ["shell(git status)", "shell(dotnet build*)"],
    "ask": ["shell(git push*)"],
    "deny": ["read(~/.ssh/**)", "edit(//etc/**)"]
  }
}
```

`mode` is `default`, `acceptEdits`, `plan`, `auto`, or `bypass`. New Sessions take it when they are created; a client can switch a Session's mode afterward with a `bind` control.
The default mode allows edits within the Session working directory, except in application data and `.git/hooks`. Rules are `Tool` or `Tool(pattern)`. [Agent core](agent.md#permissions) defines matching, the decision order, and each mode's default.
Only this file supplies rules. Project configuration cannot grant authority.
Answering a permission prompt with **Always allow** appends the suggested rules to `permissions.allow` here (an atomic replace that is refused if the file changed meanwhile) and applies the saved rules to later calls without a restart.

### Skills

At startup, Galatea discovers Skills under `skills/`. Each has a UTF-8 `SKILL.md` with YAML `name` and `description`.
The `skill` tool lists installed Skills and loads one by name. Invalid Skills produce notices. For duplicate names the first wins.
Loading a Skill grants no permission.

### MCP mounts

```json
{
  "mcp": [
    {"prefix":"repo","command":"/absolute/server","args":["--root","/absolute/workspace"]},
    {"prefix":"remote","url":"https://example.test/mcp","auth":{"env":"REMOTE_TOKEN"}}
  ]
}
```

Each mount uses exactly one `command` (with optional `args`) or `url`. URLs cannot embed credentials or fragments.
Prefixes are unique, 1–32 ASCII letters, digits, or underscores. Tools are named `mcp__<prefix>__<server tool name>`. At most 32 mounts activate.
The MCP SDK uses stdio or negotiates Streamable HTTP with legacy SSE fallback. Stdio mounts require MCP revision `2025-11-25`, reject `auth`, and inherit the host environment.
HTTP mounts accept one `auth` source, `{"env": NAME}` or `{"file": "/absolute/path"}`, read for each request. Tokens are 1–16,384 visible ASCII characters. Galatea trims credential file contents before checking the token.
Discovery allows 30 seconds. An optional mount failure appears as a startup notice. `required: true` makes the failure stop startup.
Each stdio response message and HTTP response body is limited to 4 MiB. A call has 120 seconds, and a later call reconnects when the connection has closed.
See [Execution](execution.md#mcp) for tool discovery and result handling.

### Lifecycle hooks

Declare hooks in the user `config.json`. Each optional event list runs in configuration order.

```json
{
  "hooks": {
    "session_start": [{"command": "printf '%s' 'Run the fast checks before the full suite.'"}],
    "pre_tool_use": [{"matcher": "edit|write", "command": "/absolute/path/to/check-write", "timeout_ms": 5000}]
  }
}
```

The event keys are `session_start`, `pre_tool_use`, `post_tool_use`, and `stop`.
Each entry requires a nonblank `command` without NUL. Optional integer `timeout_ms` defaults to 15,000 and accepts 1 through 300,000.
Only tool hooks accept a nonblank `matcher`. Omit it to match every tool, or use tool names or globs separated by `|`, such as `edit|write` or `mcp_*`.
[Execution](execution.md#lifecycle-hooks) defines command authority, payloads, and results.

## Project configuration

A workspace can contain `.galatea/config.json` with defaults for new Sessions in that working directory when the host has a configured provider:

```json
{"model":"your-model-id","reasoning_effort":"high"}
```

Both fields are optional nonempty strings of at most 256 UTF-8 bytes; the file is limited to 64 KiB and refuses duplicate or unknown fields and links.
Invalid project configuration refuses the new Session. Only the selected working directory's file is read; parents are not searched.
Explicit message or draft choices override project defaults; existing Sessions keep their settings.
Project defaults use the configured provider and cannot select providers, credentials, tools, permissions, limits, or hooks.

## Terminal client preferences

`tui.json` holds client-local preferences: currently the optional `avatar` object ([Terminal avatar](avatar.md)). It holds no credentials or backend settings.
The `avatar` object accepts an absolute PMX 2.0 `model` path and an optional `display` that defaults to `auto`.
The worker automatically applies secondary physics from the PMX to the primary pose.
Omit `avatar` to disable the stage. Unknown avatar fields, including the former `motion` and `layout` keys, and explicit nulls fail validation.
The terminal client reads `tui.json` at startup and atomically saves edits from the **Avatar** group in Config. Changes apply live in that client.
Config also has a **Session** group whose changes apply from the next turn and a **Global** group whose saves to `config.json` take effect after the host restarts.
The [Inspector filter](terminal-client.md#contextual-key-hints) searches the visible settings in all three groups.
The terminal [settings path picker](terminal-client.md#settings-path-picker) browses the client filesystem for path settings. The host still validates Session and Global changes.
The client reuses the terminal's native background and chooses legible foreground colors automatically; key bindings are fixed.

## ChatGPT plan

Stop the backend before changing registrations, then run:

```sh
galatea auth login
galatea auth models
```

Login shows a **Continue with ChatGPT** URL and opens a browser when one is available; over SSH or without a display it prints manual steps.
The callback listens on `127.0.0.1` and expires after five minutes. Galatea verifies the signed identity against OpenAI's published keys before saving the registration.
`auth models` lists the models available to the account without inference. See [Providers](providers.md#dialects) for identity verification.
Set `{"model":{"kind":"chatgpt","model":"your-model-id"}}` and restart Galatea.

`auth status` shows the account, plan permission, and interrupted or expired registrations. `auth consent` requests plan permission. `auth logout` revokes the session and clears local tokens; if revocation cannot be confirmed, disconnect Galatea in ChatGPT settings.
Each action accepts an absolute registration file for another account; set `model.auth_file` to use it. The default is `chatgpt/default.json`.
Registration files hold one Galatea registration; Codex credentials are refused. Keep them private.

To sign in on a remote server, run `auth login` there, run the displayed `ssh -N -L 127.0.0.1:<port>:127.0.0.1:<port> user@server` command on the computer with the browser, open the login URL there, and stop the forward after the server shows the account status.
Both port numbers must match the current login URL; rerun login for a new port after expiry or a conflict.

## Store and backup

The store is SQLite in WAL mode; [Agent core](agent.md#store) defines its schema.
This build uses schema version 4. To move on from an earlier development store, use a fresh `GALATEA_HOME` and keep the old directory.
[Store compatibility](../AGENTS.md#store-compatibility) defines when development changes require a new version.

A copy of `agent.sqlite` alone is not a consistent backup. Stop every host, then run `galatea backup /absolute/destination`.
The backup holds the database (copied with the SQLite backup API) and every Session directory. It excludes workspace files, configuration, credentials, Skills, user `AGENTS.md`, workspace memory, and running processes.
Backup refuses a non-empty destination and refuses while any host has the store open.

`galatea restore /absolute/backup` writes into an application data directory that holds no store, then installs the credential-free default configuration.
Configure providers and tools before resuming work. At startup the host settles interrupted work as cancelled or unknown. External operations require explicit new calls.

To inspect a closed store:

```sh
sqlite3 -readonly ~/.galatea/agent/agent.sqlite '.schema'
```

## Limits

| bound | value |
|---|---|
| running tasks per host | 16 |
| child agent depth | 3 |
| inline tool result | 30,000 characters; the rest is saved with a 2,000-character preview |
| provider event | 4 MiB |
| provider response | 4 MiB plus 512 bytes per output token |
| MCP pagination | 4,096 items |
| local clients | 32 attached socket connections |

A Session's budget is checked between model steps against its recorded spend, and a child's spend also counts against its root. One step can exceed the budget.
