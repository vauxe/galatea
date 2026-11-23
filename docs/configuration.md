# Configuration and operation

This reference describes the running application's commands, paths, and configuration.
[Implementation status](status.md) records work still required by the design.

## Application data

Galatea keeps configuration and state in `~/.galatea`, where `~` is the user profile directory.
Set `GALATEA_HOME` to an absolute path to use another directory; an empty value selects the default.
The directory is independent of the working directory. The backend reads configuration only from `config.json` here.

```text
config.json               # backend configuration
tui.json                  # terminal client preferences
AGENTS.md                 # optional user instructions
skills/<skill>/SKILL.md
plugins/<package>/plugin.json
chatgpt/default.json      # ChatGPT registration (when used)
chatgpt/host-id
hosts/<instance>.json     # one record per live host; shared hosts include their endpoint and access key
hosts/<instance>.lock     # held by that host while it runs
host.log
agent/agent.sqlite        # Sessions, messages, tasks
agent/store.lock
agent/owners/<root>.lock  # held by the host that runs the root Session
agent/owners/<root>.holder
agent/sessions/<id>/      # task output, saved results, attachments
```

First launch installs the bundled `config.json` and creates a fresh store; existing data is preserved.
If a store exists without `config.json`, startup fails instead of installing defaults.
Bundled agent instructions ship inside the application.

### User and workspace instructions

Every model request starts with an instruction prefix, in this order:

1. the bundled instructions;
2. the working directory;
3. `AGENTS.md` in the application data directory, when present;
4. readable workspace `AGENTS.md` files from the host read root down to the Session's working directory.

The read root is `tools.local.root` when configured, otherwise the root Session's working directory.
Instruction files must be valid UTF-8, are read without following a final link, and are limited to 64 KiB each and 64 KiB combined.
An existing file that cannot be read, decoded, or fitted prevents the model request with an error. Changes apply to the next request.

Automatic loading treats readable workspace files as project guidance; read permission does not make their content trustworthy.
Bundled rules and explicit user instructions take precedence. This precedence describes intended model behavior; it does not enforce it.
Permissions are enforced independently of what the model reads; see [Agent core](agent.md#permissions).

## Commands

Run `galatea --help` for commands and `galatea auth --help` for authentication actions. Help does not initialize data or contact a provider.

| command | behavior |
|---|---|
| `galatea` | In an interactive terminal, open the terminal client on a new conversation in the background host, starting the host when none runs. Leaving keeps the host and its work running. With redirected input or output, run a headless host in this process for the script interface; see below. |
| `galatea attach [session]` | Open the terminal client on an existing Session, named by the selector that `galatea list` prints, starting the background host when needed. With redirected input or output, relay the script interface to the background host. |
| `galatea list` | Print each Session's selector, state, title, and working directory, one per line, starting the background host when needed. |
| `galatea stop [session]` | Stop a Session's running work, or without a Session, stop the background host and all its work. It never starts a host. |
| `galatea host` | Run the host in this terminal instead of the background until Ctrl+C or **Stop background host**. It reports readiness on stderr. |
| `galatea backup <destination>` | Back up the store while no host has it open. |
| `galatea restore <source>` | Restore a backup into a new application data directory. |
| `galatea auth <action> [auth-file]` | Manage a ChatGPT registration: `login`, `consent`, `status`, `models`, `logout`. |

### Background host

One background host serves each application data directory; `hosts/supervisor.lock` keeps a second one from starting.
A launch that finds no shared host starts `galatea host --background`, which leaves the terminal's session, writes diagnostics to `hosts/supervisor.log`, and keeps running after the terminal closes.
It exits after five minutes with no attached client and no running or waiting Session. `galatea stop` stops it at once.
The background host takes its environment, including provider credentials, from the command that started it. Run `galatea stop` after changing credentials or configuration; the next launch starts a fresh host.

When an interactive client leaves while Sessions are running, it asks whether to keep that work running in the background or stop it first. **Stop background host** stops the host and all its Sessions.

Several hosts can use one application data directory at once: the background host, `galatea host`, and headless script hosts. Each root Session runs in the host that claimed it.
A client shows a Session that another live host runs as read-only and names that host; a request that needs the Session is refused until that host stops.

After script EOF, a headless host waits for accepted model steps to finish and exits; background tasks end with the process.
A signal, a broken output pipe, or Quit starts shutdown. Attached script EOF waits for pending responses, then disconnects.

Startup fixes configuration and credential sources. Restart the host after changing configuration or the launch environment.

### Shared host connections

A shared host listens on a loopback address with an automatically selected port.
After it starts listening, it publishes `hosts/<instance>.json` with its endpoint, instance, and a generated access key, and holds `hosts/<instance>.lock` while it runs.
The registry directory and records are private to the current user. Clients verify ownership, permissions, and a loopback endpoint before connecting.
A reader removes records whose lock is free, so a crashed host's record disappears on the next listing. Normal shutdown removes the record.

| bound | value |
|---|---|
| request connections | 32 |
| event streams | 32 |
| event stream queue | 8 MiB, including the current write; a full queue or a write longer than 10 seconds disconnects the client |
| unread standalone notifications | 4,096 |
| request body | received within 10 seconds |

A request handler runs until it answers or the host stops; a request the host stops before answering receives a correlated `problem` with HTTP 503.
Receipts and query results go only to the requesting connection. Live notifications go to every connected client.

## Backend configuration

`config.json` is a UTF-8 JSON object of at most 1 MiB. Duplicate and unknown fields are refused.
`model` is required; `permissions`, `tools`, `sandbox`, `mcp`, and `plugins` are optional.
Configuration holds only facts that differ between users and deployments; protective bounds are fixed in code.
The terminal client's Config tab edits saved defaults and reports when the backend needs a restart.

```json
{"model":{"kind":"stub"}}
```

The stub repeats user input and chooses no tools. The terminal client marks this demonstration mode and points to Config.

### Model providers

```json
{"model":{"kind":"openai-responses","model":"your-model-id","key_env":"OPENAI_API_KEY"}}
```

| kind | credential | default endpoint |
|---|---|---|
| `stub` | none | no network request |
| `openai-responses` | `key_env` | `https://api.openai.com/v1` |
| `openai-chat` | `key_env` | `https://api.openai.com/v1` |
| `deepseek-chat` | `key_env` | `https://api.deepseek.com` |
| `deepseek-responses` | `key_env` | `https://api.deepseek.com` |
| `anthropic` | `key_env` | `https://api.anthropic.com/v1` |
| `openai-chatgpt` | `auth_file` | `https://api.openai.com/v1` |

API keys come only from the named environment variable; configuration never holds raw credentials.
For API-key providers, `base_url` overrides the endpoint; it must be HTTP(S) without credentials, query, or fragment. `openai-chatgpt` requires the default endpoint.
Every real provider requires `model.model`. Optional fields are `max_tokens` (default 8,192), `context_window` (default 128,000), and `reasoning_effort`.
`max_tokens` must be less than `context_window`. API adapters send it as the dialect's output limit; `openai-chatgpt` sends none.
Select a DeepSeek kind explicitly for a DeepSeek endpoint; changing only `base_url` keeps OpenAI semantics.
[Providers](providers.md) defines each dialect's transport and request rules.

Automatic compaction runs when the estimated request plus `max_tokens` reaches `context_window`. A client can request it at any time.

In Config, **Global** shows **API key variable** for API-key providers and **Auth file** for `openai-chatgpt`. It shows **Base URL** for real providers. Edit `context_window`, `max_tokens`, and the [workspace root](#workspace-root) directly in `config.json`.

The terminal command `/model` applies the chosen model and reasoning effort to the current Session or draft. A started Session needs a host connection to update its binding. When the client is connected and holds a versioned settings snapshot, Enter also saves both defaults to `config.json` if no default save is pending. The host reads saved defaults on restart. Existing project overrides still apply.

### Permissions

```json
{
  "model": {"kind":"stub"},
  "permissions": {
    "mode": "acceptEdits",
    "allow": ["shell(git status)", "shell(dotnet build*)"],
    "ask": ["shell(git push*)"],
    "deny": ["read(~/.ssh/**)", "edit(//etc/**)"]
  }
}
```

`mode` is `default`, `acceptEdits`, `plan`, `auto`, or `bypass`. New Sessions take it when they are created; a client can switch a Session's mode afterward with a `bind` control.
Rules are `Tool` or `Tool(pattern)`. [Agent core](agent.md#permissions) defines matching, the decision order, and each mode's default.
Only this file supplies rules. Project configuration cannot grant authority.
Answering a permission prompt with **Always allow** appends the suggested rules to `permissions.allow` here (an atomic replace that is refused if the file changed meanwhile) and applies the saved rules to later calls without a restart.

### Workspace root

```json
{"model":{"kind":"stub"},"tools":{"local":{"root":"/absolute/workspace"}}}
```

`tools.local.root` is the absolute directory where [workspace instruction](#user-and-workspace-instructions) loading starts; `AGENTS.md` files from there down to the working directory apply. Without it, only the working directory's file applies.
It does not restrict the agent's tools; permission rules and the shell backend do. See [Execution](execution.md).
The terminal client completes `@path` references by listing the conversation's working directory itself; that listing grants the agent nothing.

### Docker Sandbox

`sandbox` selects a pre-created Docker Sandbox as the shell backend:

```json
{"model":{"kind":"stub"},"sandbox":{"cli":"/absolute/path/to/sbx","name":"existing-sandbox","workspace":"/absolute/workspace"}}
```

[Execution](execution.md#docker-sandbox) defines activation, the policy check, and the resource scope.

### Skills and plugins

At startup, Galatea discovers Skills under `skills/`. Each has a UTF-8 `SKILL.md` with YAML `name` and `description`.
The `skill` tool lists installed Skills and loads one by name. Invalid Skills produce notices; for duplicate names the first wins.
`plugins: ["package-name"]` selects packages under `plugins/` (at most 64). Galatea loads each package's `skills/` component and reports unsupported components.
Activation runs no package content, and loading a Skill grants no permission. A package's `mcp.json` is not activated; configure MCP separately.

### MCP mounts

```json
{
  "model": {"kind":"stub"},
  "mcp": [
    {"prefix":"repo","command":"/absolute/server","args":["--root","/absolute/workspace"]},
    {"prefix":"remote","url":"https://example.test/mcp","auth":{"env":"REMOTE_TOKEN"}}
  ]
}
```

Each mount uses exactly one `command` (with optional `args`) or `url`. URLs cannot embed credentials or fragments.
Prefixes are unique, 1–32 ASCII letters, digits, or underscores. Tools are named `mcp__<prefix>__<server tool name>`. At most 32 mounts activate.
HTTP mounts accept one `auth` source, `{"env": NAME}` or `{"file": "/absolute/path"}`, read for each request; tokens are 1–16,384 visible ASCII characters.
Stdio mounts reject `auth` and inherit the host environment.
Discovery negotiates MCP revision `2025-11-25`, allows 30 seconds, and publishes server tools. A failed optional mount stays unavailable with its reason; `required: true` makes a failure stop startup.
Messages are limited to 4 MiB and calls to 120 seconds. A closed connection reconnects on its next call.

## Project configuration

A workspace can contain `.galatea/config.json` with defaults for new Sessions in that working directory:

```json
{"model":"your-model-id","reasoning_effort":"high"}
```

Both fields are optional nonempty strings of at most 256 UTF-8 bytes; the file is limited to 64 KiB and refuses duplicate or unknown fields and links.
Invalid project configuration refuses the new Session. Only the selected working directory's file is read; parents are not searched.
Explicit message or draft choices override project defaults; existing Sessions keep their settings.
Project defaults use the configured provider and cannot select providers, credentials, tools, packages, permissions, or limits.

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
The callback listens on `127.0.0.1` and expires after five minutes. `auth models` lists the models available to the account without inference.
Set `{"model":{"kind":"openai-chatgpt","model":"your-model-id"}}` and restart Galatea.

`auth status` shows the account, plan permission, and interrupted or expired registrations. `auth consent` requests plan permission. `auth logout` revokes the session and clears local tokens; if revocation cannot be confirmed, disconnect Galatea in ChatGPT settings.
Each action accepts an absolute registration file for another account; set `model.auth_file` to use it. The default is `chatgpt/default.json`.
Registration files hold one Galatea registration; Codex credentials are refused. Keep them private.

To sign in on a remote server, run `auth login` there, run the displayed `ssh -N -L 127.0.0.1:<port>:127.0.0.1:<port> user@server` command on the computer with the browser, open the login URL there, and stop the forward after the server shows the account status.
Both port numbers must match the current login URL; rerun login for a new port after expiry or a conflict.

## Store and backup

The store is SQLite in WAL mode; [Agent core](agent.md#store) defines its schema.
The schema version must match the build exactly; there is no migration. For an incompatible development format, use a fresh `GALATEA_HOME` and keep the old directory.
[Store compatibility](../AGENTS.md#store-compatibility) defines when development changes require a new version.

A copy of `agent.sqlite` alone is not a consistent backup. Stop every host, then run `galatea backup /absolute/destination`.
The backup holds the database (copied with the SQLite backup API) and every Session directory. It excludes workspace files, configuration, credentials, packages, user `AGENTS.md`, and running processes.
Backup refuses a non-empty destination and refuses while any host has the store open.

`galatea restore /absolute/backup` writes into an application data directory that holds no store, then installs the credential-free default configuration.
Configure providers and tools before resuming work. Interrupted work is settled when a host first runs each Session; external operations are not replayed.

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
| local clients | 32 request connections and 32 event streams |

A Session's budget is checked between model steps against its recorded spend, and a child's spend also counts against its root. One step can exceed the budget.
