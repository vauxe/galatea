# Layout and configuration

This reference describes the running application's paths and configuration.
[Implementation status](status.md) records work still required by the design.

## Application data

Galatea keeps user configuration and runtime state in `~/.galatea` on every
platform. `~` means the operating system's user profile directory. Set
`GALATEA_HOME` to an absolute path to use another directory; an empty value
uses the default. Galatea creates missing initial files automatically.
This directory is independent of the working directory. The backend reads its
configuration only from `config.json` here. Previous platform-specific data
directories are neither discovered nor migrated.

```text
config.json
tui.json
AGENTS.md                 # optional user instructions
notes/
skills/<skill>/SKILL.md
plugins/<package>/plugin.json
plugins/<package>/skills/<skill>/SKILL.md
clients.socket
host.log
store/agent.sqlite
store/agent.lock
store/content/<sha256>
store/shell-sessions/
```

First launch installs missing bundled configuration and creates a fresh store.
Existing data is preserved. Missing configuration for an existing store is an
error. Default agent instructions are bundled in the application.

### User instructions

For each model request, App combines the bundled instructions and working paths,
then optional `AGENTS.md` in the selected application directory, then readable
workspace `AGENTS.md` files from the Session's authorized workspace root to its
working directory. The user file is `~/.galatea/AGENTS.md` by default, or
`$GALATEA_HOME/AGENTS.md` when that directory is selected. Workspace instructions
remain subject to the Session's read scope, file exclusions, and link checks.

The user file is optional and is never created automatically. It can set
preferences or a fictional persona for roleplay, for example:

```markdown
Use concise Chinese replies.
For roleplay, speak as Galatea, a fictional observatory guide.
```

Instruction files must be valid UTF-8, are read as direct file entries without
following a final symbolic link, and are bounded at 64 KiB each. The combined
text is also bounded at 64 KiB. A missing user file contributes nothing; an
existing file that cannot be read, decoded, or fit prevents the model request
with an explicit error. Galatea does not load or fall back to `seed.md`.
Changes take effect on the next model request; unchanged sources produce the
same prefix.

## Commands

With no arguments, Galatea opens the terminal client. `open` reads plain lines
or JSONL requests from stdin, and `--request '<json>'` sends one request and
prints its correlated admission receipt or query response. All three connect
to the shared backend at `clients.socket`, starting it automatically if needed.
The started backend detaches from the client's terminal and writes diagnostics
to `host.log` using an internal `serve --idle-exit --detach` invocation. It
reads configuration and environment credentials at startup; restart it after
changing either. EOF on `open` waits for outstanding admission
receipts and query responses, not for task completion. Client exit leaves
admitted work running, including shell work.

`serve` runs the backend in the foreground until stopped. `serve --idle-exit`
exits after local clients disconnect and no work can progress without new
input. Future timers, retries, deadlines, and ready deferred completions keep it
running; paused or waiting-for-user Sessions alone do not. An automatically
started backend uses this idle policy. Configured HTTP input keeps the backend
running even when it was started automatically. Clients can reconnect to saved
Session snapshots.

`limits.max_clients` defaults to 32. The socket is owner-only on Unix; its
containing application directory must remain private. Startup holds the
store lock before replacing a stale socket and refuses ordinary files or links
at that path. Normal shutdown removes its socket.

Each connection has an 8 MiB output queue, including the current write. A full
queue or a write that takes more than ten seconds disconnects that client.
Receipts and queries go only to the requesting connection; live notifications
go to connected local clients. No connection replays provisional output.

Plain input starts a new conversation on each `open` invocation. JSON messages
with the same `session` selector resume its stored working directory. Each
local connection initializes its default working directory from that client's
current directory. A message can supply a different absolute `workdir` when
creating a Session; an existing Session keeps its binding. When local workspace
access is enabled with `tools.local.root`, the selected directory must fit that
root. See the [client protocol](client.md#local-connection-handshake).

## Top-level configuration

The terminal client saves display and shortcut preferences in `tui.json` in
the same application directory. Change them through `/settings` →
Interface. They apply immediately in that client and load when another
client starts. This file contains no model credentials or backend settings.
Backend defaults edited through Settings are saved in `config.json`; the
panel distinguishes saved defaults from active configuration and reports when
a backend restart is required. Changing a Session binding takes effect for
that Session without restarting the backend.

`config.json` is a UTF-8 JSON object, at most 1 MiB. Duplicate and unknown
fields are rejected. `model` is required; `limits`, `tools`, `sandbox`, `mcp`,
`plugins`, `presets`, `compaction`, and `inputs` are optional. Restart after
changing configuration.

```json
{"model":{"kind":"stub"}}
```

The stub echoes user input and does not choose tools.

## Project configuration

A local workspace can contain `.galatea/config.json` with defaults for new
Sessions in that working directory:

```json
{"model":"your-model-id","reasoning_effort":"high"}
```

Both fields are optional nonempty strings of at most 256 UTF-8 bytes. Omitted
fields inherit the active user configuration. The file is bounded to 64 KiB;
duplicate or unknown fields, malformed JSON, and links are refused. Invalid
project configuration prevents a new Session from being admitted rather than
silently falling back. Explicit message or terminal draft choices override
project defaults. Existing Sessions, including resumed Sessions and children,
retain their saved bindings. HTTP does not load project configuration.

Only the selected working directory's `.galatea/config.json` is read. Galatea
does not search parents or merge several project layers. If this `.galatea`
directory is the selected user application directory, it is not loaded again
as project configuration. Local clients can query the combined model defaults
through Settings with `workdir`; saved and effective user settings remain
separate. Changes affect subsequent new Sessions without restarting the backend.

Project defaults use the already activated user provider. They cannot select
providers, redirect credentials, add tools or packages, change access scopes,
or override backend limits. A local operator selects the workspace; this
limited configuration does not run project code or establish new authority.
The file may be committed with the project. Galatea's file tools can read
project configuration. File patches refuse `.galatea` at a file authority root
or beneath it; separately granted notes remain writable. Shell and external tools
require their own filesystem policy; file-tool restrictions are not a process
sandbox.

Workspace `.galatea` contains project configuration, not generated artifacts.
Workspace runtime copies use `artifacts/galatea`. User-level `~/.galatea` also
contains the runtime state listed above.

## Model providers

```json
{
  "model": {
    "kind": "openai-responses",
    "model": "your-model-id",
    "key_env": "OPENAI_API_KEY"
  }
}
```

| kind | credential | default endpoint |
|---|---|---|
| `stub` | none | no network request |
| `openai-responses` | `key_env` | `https://api.openai.com/v1` |
| `openai-chat` | `key_env` | `https://api.openai.com/v1` |
| `anthropic` | `key_env` | `https://api.anthropic.com/v1` |
| `openai-chatgpt`, `openai-chatgpt-lite` | `auth_file` | `https://chatgpt.com/backend-api/codex` |

API keys come only from the named environment variable. Subscription adapters
use an absolute `auth_file`, defaulting to the selected Codex `auth.json`
under `$CODEX_HOME` or `$HOME/.codex`. They bind its principal at activation;
changing accounts requires restarting Galatea. Configuration never contains
raw credentials. `base_url` overrides an HTTP(S) endpoint without embedded
credentials, a query, or a fragment.

Optional model fields are `max_tokens` (8,192), `context_window` (128,000),
`max_concurrent_turns` (4), and `reasoning_effort`. Output tokens must leave
room for input in the context window.

`capabilities` accepts `parallel_tool_calls`, `strict_schema`,
`reasoning_replay` (`none`, `same_model`, `always`), `reasoning_field`
(`reasoning`, `reasoning_content`), and `reasoning_summary` (`none` disables it).
Chat Completions defaults to conservative capabilities; its reasoning replay
requires a field name. Other native adapters enable parallel tools and strict
schemas by default, with reasoning replay restricted to the same model.
Strict mode is used only when it preserves the tool's original schema.

## Context and compaction

`model.context_window` bounds the request and reserved output. For a retained
response from the same model and dialect, Runtime estimates replay from its
reported output tokens plus framing; it does not count the native and neutral
copies twice. Unmeasured content uses one token per original UTF-8 byte, with
128 tokens per request, declaration, transcript item, and content part for
framing. Database wrappers and storage escaping are excluded. Image allowances
follow [Context and memory](memory.md#content). These are estimates, not exact
input tokenization; reported input usage replaces the reservation.
The optional `compaction` object accepts:

| field | default | accepted values |
|---|---|---|
| `model` | Session model | model identifier on the same configured provider |
| `context_window` | `model.context_window` | positive; requires `compaction.model` and space for output |
| `threshold_tokens` | three quarters of `context_window` | positive and below the window |
| `keep_recent_turns` | 2 | nonnegative integer |
| `max_summary_bytes` | 4,096 | 1–65,024 |

A request above the threshold triggers compaction when a complete earlier
round can be summarized. Runtime reduces the retained turn count when needed.
When a batch is too large, fitting messages wait for successive turns. A message
that cannot fit by itself after compaction is refused with a recorded reply;
its original text remains in history. Instructions, presentations, and native
tool pairs are never cut to make room. If those cannot fit, the Session pauses
with a recorded problem. `compact` also requests compaction. A selected summary
model uses the same provider endpoint, credentials, budget, output cap, and
Attempt limit; it does not change the Session's model.
See [Context and memory](memory.md#compaction) for the lifecycle.

## Docker Sandbox and local tools

File tools are enabled by default in each new local Session's requested working
directory. `tools.local.root` sets an absolute ceiling for local workspace
access; it does not make every directory beneath it a new Session's default
scope. `enabled: false` disables workspace file access. Notes and retained
content references remain available. `excluded` is a list of absolute paths;
the application data directory is also excluded from workspace access. Path
traversal and links are refused. A `bind` control can change a local Session's
scope within configured authority; child Sessions can only narrow it. When no
root is configured, HTTP Sessions receive notes access only.

```json
{
  "model": {"kind":"stub"},
  "tools": {"local":{"root":"/absolute/workspace","excluded":[]}},
  "sandbox": {
    "cli":"/absolute/path/to/sbx",
    "name":"existing-sandbox",
    "workspace":"/absolute/workspace"
  }
}
```

`sandbox` enables the durable shell. Its configured `workspace` supplies the
shell's fixed filesystem root. If `tools.local.root` is set, the two paths must
match. The sandbox workspace must not overlap application data. Activation
verifies the existing `shell` sandbox and policy through the configured CLI;
it never creates a sandbox.
Linux/Android and `/usr/bin/setsid` are required. A Windows `sbx.exe` can be
selected from WSL; workspace paths remain Linux paths. The shell needs the
Session's full sandbox workspace scope because it cannot enforce a narrower
host-file scope. See [Durable shell](shell.md).

`tools.result_window_ms` defaults to 1,000. It controls how long Runtime waits
for tool results before allowing a useful Input to continue the model loop.
`tools.inline_result_bytes` defaults to 16,384 and must be positive. Larger
text results are saved by reference; `open` reads their full content.

## Session execution settings

Use a `bind` control to change a Session's model, reasoning effort, working
directory, tools, or file scopes between model requests. For example:

```json
{"kind":"control","id":"model-1","session":"main","control":"bind","model":"another-model","reasoning_effort":"high"}
```

The selected model uses the configured provider. The Session saves these
settings, including an explicit cleared reasoning override, across restart.
Configuration defaults apply to new Sessions. Paths must remain within
configured file authority; a binding cannot make unavailable tools available.
Removing workspace write access removes write-capable external tools. Separately
authorized notes remain editable through file tools. See the
[client protocol](client.md#inbound-objects) for partial updates and redelivery.

## Named checks

`tools.checks` maps requirement names to MCP tools with fixed arguments,
commands in the configured Docker Sandbox, or reviews of saved file contents. Activation fails if the target or
sandbox is unavailable. A Session needs `check` and the underlying tool's
authority; command checks require `shell` access to the whole sandbox workspace.

```json
"checks": {
  "tests": {"tool":"ci_verify", "arguments":{"suite":"unit"}}
}
```

Place this object inside `tools`. The model calls `check` with
`{"name":"tests"}`. The checker returns a JSON object with
`verdict` (`pass`, `fail`, or `unknown`) and `version` (the SHA-256 digest of the
checked input). It can put the object in MCP `structuredContent` or a text
part. Equivalent receipts in both representations are accepted. Other output is
retained as evidence. The checker establishes the input
version; Galatea does not infer it from an exit code or the current workspace.
A missing version cannot pass. Missing, malformed, or conflicting receipts
produce `unknown`. Check execution and uncertainty follow the underlying
tool's recorded retry and reconciliation conditions.

A command entry uses `command` and optional `workdir` instead of `tool` and
`arguments`:

```json
"checks": {"tests": {"command":"./verify", "workdir":"."}}
```

The command prints its receipt as one JSON line among its output. Galatea
retains the full bounded log. Conflicting receipts, malformed JSON lines,
incomplete capture, and a passing receipt with a nonzero exit code cannot pass.
The command must identify the input version it actually checked. A zero exit
code by itself is insufficient.

Command checks use the durable shell worker and the original Call identity.
After interruption, reconciliation observes the same process and output; it
does not start the command again. An expired Attempt leaves an unknown result
for reconciliation and does not prove that the command stopped.

A review entry supplies a rubric and files, with an optional model preset:

```json
"checks": {"quality": {"review": {
  "rubric":"Check the answer for unsupported claims.",
  "files":["answer.md"], "preset":"review"
}}}
```

Galatea captures complete files within the parent's admitted and current read
scope, saves their exact bytes, and identifies the manifest of paths and
digests as the checked version. The existing content limits apply; a file
larger than the 256 KiB complete-file read limit is refused. The reviewer gets
this snapshot and rubric, without the producer's conversation or private plan.
It uses `open` to read the saved content; it has no live filesystem access.
The parent must grant `check`, `delegate`, and `open`. A review preset may
select the model, reasoning effort, and a subset of `open`, `status`, and `recall`.
It cannot add file access, change the working directory, or use `isolated: true`;
the reviewer reads the retained snapshot rather than a workspace copy.

The initial result is pending and unknown. The child later returns a JSON
verdict and reason through its ordinary report. Runtime attaches the saved
version and records the final evidence on the original check Call. Invalid or
unfinished reviews stay unknown. Waiting releases execution capacity, and
restarting resumes the same child and snapshot. Review judgments remain fallible.

## Delegation

`delegate` accepts `start`, `steer`, and `cancel`. Start requires `objective`.
Optional `inputs` is text or an object with `text` and `references` (content
SHA-256 digests already readable by the parent). `tools`, `workdir`, `read_scope`,
`write_scope`, and a UTC `deadline` can narrow the parent's assignment. Empty
`write_scope` also disables tools marked as writing. Children inherit the model
unless a preset selects another one, and share the root's token budget. `limits.max_subagents` bounds active children;
root Session capacity does not count them.

An optional `presets` object supplies named defaults for `delegate.start`:

```json
{"presets":{"review":{"model":"review-model-id","write_scope":[]}}}
```

Each preset accepts `model`, `reasoning_effort`, `tools`, `workdir`, `read_scope`,
`write_scope`, and `isolated` (default `false`).
Models use the configured provider endpoint, credentials, output cap, and context
window; choose a window supported by every selected model. Paths are absolute.
Explicit brief fields override defaults, but cannot exceed parent authority.
With `isolated: true`, delegation copies readable workspace files into
`<workdir>/artifacts/galatea/delegates/<call-id>/work/` and maps the child's file scopes
there. It omits `.git`, delegation copies, and configured excluded paths;
links are refused. A copy is limited to 1 GiB, 100,000 entries, and 64 directory
levels, and stops on cancellation. The parent must have permission to read the
source and create the copy. Other granted resources, such as notes, remain
under their inherited scope.

The current shell grants the original whole workspace and is withheld from
an isolated child. Copying does not create a process sandbox. Completed copies
remain for retries and artifact integration; remove them only after associated
work ends. Backups do not include workspace files. Changing preset defaults
applies to new children; existing assignments retain their recorded binding.

Optional `requirements` names configured checks for the returned work. The child
must have `check` and the selected checker's authority. Ordinary children run
these checks before reporting their results, including failed or missing checks.
With `goal: true`, the child instead pursues the brief through the same goal
loop as a root Session. Its report includes the goal outcome. A waiting child
sends the parent what it needs; waiting does not finish the assignment.

Start returns a Call `handle` and child Session identity immediately. Use that
handle with `steer` and `message`, or with `cancel`. Child replies become sourced
messages on the parent. The final report arrives separately and refers to
already delivered replies. A natural final response ends an ordinary child
when no guidance or work remains. Deadlines and cancellation produce terminal
reports; neither claims verified success.

`steer` may include a `brief` object with updated `objective`, `inputs`, `tools`,
`workdir`, `read_scope`, `write_scope`, `requirements`, `goal`, or `deadline`.
Omitted fields stay as recorded. Scope can only narrow, assigned requirements
cannot be removed, and a deadline can only shorten. Revising a continued brief
also revises its goal; `goal: false` clears it and returns a cancelled outcome. The message and
revision commit together; the next request presents the revised assignment.
A retried Call neither creates another child nor reapplies an old revision.

Pausing a parent pauses descendants. Resuming it preserves independent child
pauses. Parent access changes also narrow descendant access. A full parent
message queue delays child replies without spending Attempts. Derived results
and pending acknowledgements do not consume message capacity.

## Timers

The `timer` tool accepts `schedule` with `due` (an ISO 8601 UTC instant ending
in `Z`) and `text`, or `cancel` with a returned `handle`. Scheduling returns
immediately. Runtime records the owed notice and delivers it once when due,
including after restart. It does not keep a process alive while the host is
stopped; overdue notices arrive at the next launch. Waiting uses no execution
slot and does not call the model. `status` lists pending completions.

Session cancellation cancels its pending timers. A paused Session can receive
a due notice but cannot act on it until resumed. Cleanup and portable backup
preserve owed notices and their content.

## Notes

Notes default to `notes/` in application data. `tools.local.notes` can select
another absolute directory; it cannot expose other application data. File
tools expose this directory alongside the workspace. Runtime creates needed
plan directories; the agent creates the files only when useful.

The plan is `sessions/<session-id>/plan.md`; `index.md` points to shared notes.
On the first request, after compaction, and after backup restore, Runtime records a bounded
presentation of these files when present. Later file changes do not alter
that recorded text. Each presentation retains exact content references and
up to 8 KiB of preview per file. Files above 256 KiB receive an omission notice
and remain readable through `open`.

## Agent Plugins and Skills

Direct Skills under `skills/` are discovered at startup. Each has a UTF-8
`SKILL.md` with YAML `name` and `description`. The `skill` tool lists, loads,
and reads confined resources. Changed instructions require reactivation.
Invalid discovered Skills produce notices; duplicate names keep the first.
Skills stay in their installed directories. Loading instructions and reading
resources requires no workspace copy or local workspace access. Shell execution
requires the configured sandbox to expose the script and its dependencies;
loading a Skill grants no filesystem or execution permissions. See
[Packages](tool-interface.md#packages).

`plugins: ["package-name"]` explicitly selects packages under `plugins/`.
Selected manifests must satisfy the supported Agent Plugins format. Galatea
loads their fixed `skills/` component and reports unsupported components.
Package content is not executed and cannot grant authority. Configure MCP
separately; a package's `mcp.json` is not activated.

## MCP mounts

```json
{
  "model": {"kind":"stub"},
  "mcp": [
    {"prefix":"repo","command":"/absolute/server","args":["--root","/absolute/workspace"]},
    {"prefix":"remote","url":"https://example.test/mcp"}
  ]
}
```

Each mount uses exactly one `command` or `url`. Prefixes are unique; tool
names become `<prefix>_<server-name>`. Optional `max_message_bytes` defaults
to 4 MiB, `discovery_timeout_ms` to 30,000, and `call_timeout_ms` to 120,000.
Discovery negotiates MCP revision `2025-11-25` and publishes server tools only.
An incomplete discovery fails the mount. At most 32 mounts activate.

`writes` defaults to `true`; set it to `false` only for a read-only service.
Writing mounts are withheld when a Session has no write scope. HTTP mounts
accept `auth: {"env":"TOKEN_ENV"}` or `auth: {"file":"/absolute/token-file"}`.
The bounded bearer token is read for each request; its source is part of the
adapter fingerprint. Stdio processes use their inherited environment.

Large registries use the `tools` discovery tool. Selections retain exact
contract keys and apply to following requests. They cannot add permissions.

## Limits

The optional `limits` object accepts positive integers:

| field | default |
|---|---|
| `max_running_calls` | 16 |
| `max_attempts` | 3 |
| `max_pending_inputs` | 128 |
| `max_root_sessions` | 128 |
| `max_clients` | 32 |
| `max_subagents` | 8 |
| `max_output_repairs` | 3 |
| `max_goal_continuations` | 5 |
| `attempt_timeout_ms` | 120,000 |
| `max_provider_response_bytes` | 4,194,304 |
| `max_model_envelope_bytes` | 262,144 |

Completed work releases execution capacity. Unknown model usage retains its
reservation. An authorized `budget` control can raise a Session's token budget;
`resume` does not bypass that budget.

`max_goal_continuations` caps consecutive goal continuations without cited new
progress. Reaching it pauses work; `resume` resets the allowance.
Invalid decisions from current requests and missing-decision reminders count
toward the same no-progress bound. Neither condition means success.

`limits.max_history_bytes` optionally enables history cleanup; it accepts a
nonnegative byte count and is unset by default. It counts retained record
payloads, excluding durable metadata, notes, and content files. A pass runs
after recovery and before clean shutdown, removing at most 128 eligible
payloads. Protected context and bounded passes can leave usage above the limit.
See [retention](memory.md#retention) for the protection rules.

Content cleanup runs only when no work can be producing an uncommitted result.
It removes unreferenced bytes and recognized orphan files in bounded passes.
The database records unavailability before files are deleted. `recall` retains
identities, source, outcome, usage, original length, and digest after payload
removal, and reports the detail as `unavailable`.

## Store and backup

`Store` owns SQLite and content files. [Schema.fs](../src/Galatea.Runtime/Schema.fs)
contains the complete SQL schema. SQL structure and stored records must match
the current build; incompatible data is rejected without migration or field
defaults. Select fresh development data for an incompatible format and preserve
the original store.

To inspect a closed store with SQLite:

```sh
sqlite3 /absolute/data/galatea/store/agent.sqlite '.schema'
```

The live database uses WAL; copying `agent.sqlite` alone is not a consistent
backup. Stop the host, finish shell commands, and collect their output before
creating a portable snapshot:

```sh
dotnet run --project src/Galatea.App --no-build -- backup /absolute/backup
```

`backup` takes a SQLite snapshot and copies retained content and notes with a
SHA-256 manifest. It refuses running or unresolved shell workers, unread shell
output, changed note files, links, and an existing destination. Avoid editing
notes during the snapshot. It excludes workspace files, shell workers,
configuration, credentials, packages, and user `AGENTS.md`; preserve those
separately when needed.

`restore /absolute/backup` verifies the manifest and database before publishing
them in the selected application data directory, which must not already exist.
It installs the bundled credential-free configuration. Restore user `AGENTS.md`
separately when needed. Configure the intended providers and tools before
resuming work. Every restored Session
starts paused; children inherit the root pause and retain their own controls.
Notes paths follow the restored directory. Existing Calls
keep their recorded bindings and unknown effects are never blindly retried.
Pausing still permits adapter reconciliation of existing effects.

Runtime callers can use `Backup.create` and `Backup.restore` directly. The App
command additionally enforces the shell preconditions. Neither backup path
replaces a filesystem backup of the workspace.

## HTTP input

The shared backend enables HTTP when `inputs.http` is configured, whether it was
started with `serve` or automatically by a local client:

```json
{"inputs":{"http":{"listen":"http://127.0.0.1:7341/","principals":{"automation":"GALATEA_AUTOMATION_TOKEN"}}}}
```

`principals` maps 1–64 identity names to environment variable names, never raw
tokens. Values must be distinct and nonempty; restart to rotate credentials.
These principals may use the configured tools and control their own Sessions.
They have no operator authority. The listener accepts only a loopback IP and
root path; place a TLS reverse proxy in front for remote access.

Requests are limited to 1 MiB and 10 seconds; responses and event queues to
8 MiB. `limits.max_clients` also bounds concurrent HTTP requests and event
streams, independently of local socket clients. With no `tools.local.root`, new
HTTP Sessions can use notes but receive no local workspace file scope.
The [HTTP protocol](client.md#http-input) uses the same durable admission and
history as local clients.
