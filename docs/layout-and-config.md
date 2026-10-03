# Layout and configuration

This reference describes the running application's paths and configuration.
[Implementation status](status.md) records work still required by the design.

## Application data

On every platform, Galatea keeps user configuration and runtime state in `~/.galatea`.
`~` means the operating system's user profile directory.
To use another directory, set `GALATEA_HOME` to an absolute path.
An empty value selects the default.
Galatea creates missing initial files automatically.

This directory is independent of the working directory.
The backend reads its configuration only from `config.json` here.
Galatea does not discover or migrate previous platform-specific data directories.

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
Galatea preserves existing data.
If an existing store has no configuration, startup fails.
Default agent instructions are bundled in the application.

### User instructions

For each model request, App first combines the bundled instructions and working paths.
App then adds the selected application directory's optional `AGENTS.md`.
Finally, App adds readable workspace `AGENTS.md` files in directory order.
This order starts at the Session's authorized workspace root and ends at its working directory.

By default, the user file is `~/.galatea/AGENTS.md`.
If `GALATEA_HOME` selects another directory, the user file is `$GALATEA_HOME/AGENTS.md`.
Workspace instructions remain subject to the Session's read scope, file exclusions, and link checks.

The user file is optional.
Galatea does not create it automatically.
It can set preferences or a fictional persona for roleplay, for example:

```markdown
Use concise Chinese replies.
For roleplay, speak as Galatea, a fictional observatory guide.
```

Instruction files must contain valid UTF-8.
App reads direct file entries without following a final symbolic link.
Each file has a 64 KiB limit.
The combined text also has a 64 KiB limit.

A missing user file contributes nothing.
If App cannot read, decode, or fit an existing file, App prevents the model request and reports an error.
Galatea does not load or fall back to `seed.md`.

Changes take effect on the next model request.
Unchanged sources produce the same prefix.

### Instruction trust and precedence

Automatic loading uses readable workspace `AGENTS.md` files as project instructions.
Read permission permits loading; it does not verify that the content is trustworthy.
File order determines presentation order, not authority.

Bundled runtime rules and explicit user instructions take precedence over workspace instructions.
Workspace instructions cannot revise recorded objectives or required checks.
This precedence defines intended model behavior.
It does not technically enforce instruction compliance or prevent prompt injection.

Runtime and action adapters enforce configured and Session authority independently of the model's interpretation.
The [tool authority contract](tool-interface.md#authority) defines that execution boundary.

## Commands

With no arguments, Galatea opens the terminal client and requires interactive stdin and stdout.
If you redirect either stream, use `open` or `--request`.
`open` reads plain lines or JSONL requests from stdin.
`--request '<json>'` sends one request.
It prints the correlated admission receipt or query response.

All three connect to the shared backend at `clients.socket`.
If necessary, they start the backend automatically.
The started backend detaches from the client's terminal and writes diagnostics to `host.log` using an internal `serve --idle-exit --detach` invocation.

Startup fixes configuration and credential sources.
When it authorizes requests, App reads model API-key values.
After you change configuration or the launch environment, restart the backend.

EOF on `open` waits for outstanding admission receipts and query responses, not for task completion.
Client exit leaves admitted work running, including shell work.

`serve` runs the backend in the foreground until stopped.
`serve --idle-exit` exits after local clients disconnect and no work can progress without new input.
Future timers, retries, deadlines, and ready deferred completions keep the backend running.
Paused or waiting-for-user Sessions alone do not keep it running.
An automatically started backend uses this idle policy.
Configured HTTP input keeps the backend running even when it was started automatically.

Clients can reconnect to saved Session snapshots.

`limits.max_clients` defaults to 32.
On Unix, only the owner can access the socket.
Keep its application directory private.
Startup holds the store lock before replacing a stale socket and refuses ordinary files or links at that path.
Normal shutdown removes its socket.

Each connection has an 8 MiB output queue, including the current write.
A full queue or a write that takes more than ten seconds disconnects that client.
Receipts and queries go only to the requesting connection.
Live notifications go to connected local clients.
No connection replays provisional output.

Plain input starts a new conversation on each `open` invocation.
JSON messages with the same `session` selector resume its stored working directory.

Each local connection initializes its default working directory from that client's current directory.
When it creates a Session, a message can supply a different absolute `workdir`.
An existing Session keeps its binding.
When local workspace access is enabled with `tools.local.root`, the selected directory must fit that root.
See the [client protocol](client.md#local-connection-handshake).

## Top-level configuration

The terminal client saves display and shortcut preferences in `tui.json` in the same application directory.
Change them through `/settings` → Interface.
They apply immediately in that client and load when another client starts.
This file contains no model credentials or backend settings.

Settings saves edited backend defaults in `config.json`.
The panel distinguishes saved defaults from active configuration.
It reports when the backend needs a restart.

Changing a Session binding takes effect for that Session without restarting the backend.

`config.json` is a UTF-8 JSON object with a 1 MiB limit.
App rejects duplicate and unknown fields.
`model` is required.
`limits`, `tools`, `sandbox`, `mcp`, `plugins`, `presets`, `compaction`, and `inputs` are optional.
After you change configuration, restart the backend.

```json
{"model":{"kind":"stub"}}
```

The stub echoes user input and does not choose tools.

## Project configuration

A local workspace can contain `.galatea/config.json` with defaults for new Sessions in that working directory:

```json
{"model":"your-model-id","reasoning_effort":"high"}
```

Both fields are optional nonempty strings of at most 256 UTF-8 bytes.
Omitted fields inherit the active user configuration.
The file has a 64 KiB limit.
App refuses duplicate or unknown fields, malformed JSON, and links.

If project configuration is invalid, App refuses admission of a new Session.
App does not substitute other defaults.

Explicit message or terminal draft choices override project defaults.
Existing Sessions, including resumed Sessions and children, retain their saved bindings.
HTTP does not load project configuration.

Only the selected working directory's `.galatea/config.json` is read.
Galatea does not search parents or merge several project layers.
If this `.galatea` directory is the selected user application directory, it is not loaded again as project configuration.
Local clients can query the combined model defaults through Settings with `workdir`.
Saved and effective user settings remain separate.
Changes affect subsequent new Sessions without restarting the backend.

Project defaults use the already activated user provider.
They cannot select providers or redirect credentials.
They cannot add tools or packages, change access scopes, or override backend limits.
A local operator selects the workspace.
This limited configuration does not run project code or establish new authority.

The file may be committed with the project.
Galatea's file tools can read project configuration.
File patches refuse `.galatea` at a file authority root or beneath it.
Separately granted notes remain writable.

Shell and external tools require their own filesystem policy.
File-tool restrictions do not create a process sandbox.

Workspace `.galatea` contains project configuration, not generated artifacts.
Workspace runtime copies use `artifacts/galatea`.
User-level `~/.galatea` also contains the runtime state listed above.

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

API keys come only from the named environment variable.
Subscription adapters use an absolute `auth_file`, defaulting to the selected Codex `auth.json` under `$CODEX_HOME` or `$HOME/.codex`.
At activation, subscription adapters bind the credential's principal.
To change accounts, restart Galatea.
Configuration never contains raw credentials.
`base_url` overrides an HTTP(S) endpoint without embedded credentials, a query, or a fragment.

App rejects unknown `kind` values.
Every real provider requires `model.model`.
The stub uses the fixed model name `stub`.
Only subscription providers accept `auth_file`; only API providers accept `key_env`.

Optional model fields are `max_tokens` (8,192), `context_window` (128,000), `max_concurrent_turns` (4), and `reasoning_effort`.
Token and turn limits must be positive integers.
`max_tokens` must leave room for input in the context window.

Runtime uses it to reserve output tokens before each model request.
The API adapters also send `max_tokens` as the provider's output limit.
`openai-chatgpt` and `openai-chatgpt-lite` do not send an output limit.

For those adapters, this setting reserves budget and context space but does not cap the response.
Observed usage above the reservation still counts against the root budget.

`capabilities` accepts `parallel_tool_calls`, `strict_schema`, `reasoning_replay` (`none`, `same_model`, `always`), `reasoning_field` (`reasoning`, `reasoning_content`), and `reasoning_summary` (`none` disables it).
Chat Completions defaults to conservative capabilities.
Its reasoning replay requires a field name.
Other native adapters enable parallel tools and strict schemas by default, with reasoning replay restricted to the same model.
If strict mode preserves the tool's original schema, the adapter can use it.

## Context and compaction

`model.context_window` bounds the request and reserved output.
For a retained response from the same model and dialect, Runtime estimates replay from reported output tokens plus framing.
Runtime counts the native and neutral representations once.

Unmeasured content uses one token per original UTF-8 byte.
Framing adds 128 tokens per request, declaration, transcript item, and content part.
The estimate excludes database wrappers and storage escaping.
Image allowances follow [Context and memory](memory.md#content).

These estimates do not give exact input tokenization.
Reported input usage replaces the reservation.

The optional `compaction` object accepts:

| field | default | accepted values |
|---|---|---|
| `model` | Session model | model identifier on the same configured provider |
| `context_window` | `model.context_window` | positive; requires `compaction.model` and space for output |
| `threshold_tokens` | `3 × floor(model.context_window / 4)` | positive and below `model.context_window` |
| `keep_recent_turns` | 2 | nonnegative integer |
| `max_summary_bytes` | 4,096 | 1–65,024 |

If a request exceeds the threshold and a complete earlier round can be summarized, Runtime starts compaction.
Runtime reduces the retained turn count when needed.

When a batch is too large, fitting messages wait for successive turns.
If a message cannot fit by itself after compaction, Runtime refuses it with a recorded reply.
Its original text remains in history.

Runtime does not cut instructions, presentations, or native tool pairs to make room.
If those cannot fit, the Session pauses with a recorded problem.

`compact` also requests compaction.
A selected summary model uses the same provider endpoint, credentials, budget, `max_tokens`, and Attempt limit.
It does not change the Session's model.
See [Context and memory](memory.md#compaction) for the lifecycle.

## Docker Sandbox and local tools

By default, file tools access each new local Session's requested working directory.
`tools.local.root` sets an absolute ceiling for local workspace access.
A new Session's default scope does not include every directory beneath that root.
`enabled: false` disables workspace file access.
Notes and retained content references remain available.

`excluded` is a list of absolute paths.
Workspace access also excludes the application data directory.
File tools refuse path traversal and links.

A `bind` control can change a local Session's scope within configured authority.
Child Sessions can only narrow that scope.
When no root is configured, HTTP Sessions receive notes access only.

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

`sandbox` enables the durable shell.
Its configured `workspace` supplies the shell's fixed filesystem root.
If `tools.local.root` is set, the two paths must match.
The sandbox workspace must not overlap application data.
Activation verifies the existing `shell` sandbox and policy through the configured CLI.
Galatea does not create a sandbox.

If `tools.local.enabled` is `false`, sandbox activation fails.

Activation runs `sbx version`, `sbx ls --json`, and `sbx policy ls <name> --json`.
The selected name must match exactly one sandbox row.
That row must identify the `shell` agent and a nonblank status.
Its mounted workspace must match the configured workspace.
The binding fingerprint includes the CLI path, version, sandbox name, agent, workspace, and canonical policy digest.

Before a new shell launch, App checks the policy digest again.
If the digest differs from the activated binding, App refuses the launch.

Production requires Linux or Android with `/usr/bin/setsid`.
From WSL, configuration can select a Windows `sbx.exe`.
Workspace paths remain Linux paths.

The shell needs the Session's full sandbox workspace scope because it cannot enforce a narrower host-file scope.
See [Durable shell](shell.md).

`tools.result_window_ms` defaults to 1,000 and must be a positive integer.
It controls how long Runtime waits for tool results before allowing a useful Input to continue the model loop.
`tools.inline_result_bytes` defaults to 16,384 and must be positive.
App saves larger text results by reference.
`open` reads their full content.

## Session execution settings

Use a `bind` control to change a Session's model, reasoning effort, working directory, tools, or file scopes between model requests.
For example:

```json
{"kind":"control","id":"model-1","session":"main","control":"bind","model":"another-model","reasoning_effort":"high"}
```

The selected model uses the configured provider.
The Session saves these settings, including an explicit cleared reasoning override, across restart.
Configuration defaults apply to new Sessions.

Paths must remain within configured file authority.
A binding cannot make unavailable tools available.
Removing workspace write access removes write-capable external tools.
Separately authorized notes remain editable through file tools.
See the [client protocol](client.md#inbound-objects) for partial updates and redelivery.

## Named checks

`tools.checks` maps requirement names to configured checkers.
A checker uses an MCP tool with fixed arguments, a Docker Sandbox command, or a review of saved file contents.
If the target or sandbox is unavailable, activation fails.
A Session needs `check` and the underlying tool's authority.
Command checks require `shell` access to the whole sandbox workspace.

```json
{
  "checks": {
    "tests": {"tool":"ci_verify", "arguments":{"suite":"unit"}}
  }
}
```

Place this object inside `tools`.
The model calls `check` with `{"name":"tests"}`.

The checker returns a JSON object with `verdict` and `version`.
`verdict` is `pass`, `fail`, or `unknown`.
`version` is the SHA-256 digest of the checked input.
It can put the object in MCP `structuredContent` or a text part.
Galatea accepts equivalent receipts in both representations.
Galatea retains other output as evidence.

The checker establishes the input version.
Galatea does not infer that version from an exit code or the current workspace.
A missing version cannot pass.
Missing, malformed, or conflicting receipts produce `unknown`.
Check execution and uncertainty follow the underlying tool's recorded retry and reconciliation conditions.

A command entry uses `command` and optional `workdir` instead of `tool` and `arguments`:

```json
{
  "checks": {"tests": {"command":"./verify", "workdir":"."}}
}
```

The command prints its receipt as one JSON line among its output.
Galatea retains the full bounded log.
Conflicting receipts, malformed JSON lines, incomplete capture, and a passing receipt with a nonzero exit code cannot pass.
The command must identify the input version it actually checked.
A zero exit code by itself is insufficient.

A workspace-local checker such as `./verify` can be edited by a producer with workspace write access.
Its receipt is project feedback, not independent acceptance.
Independent acceptance requires a trusted checker and validation dependencies outside the producer's mutation authority.
See [Completion and publication](tool-interface.md#completion-and-publication).

Command checks use the durable shell worker and the original Call identity.
After interruption, reconciliation observes the same process and output.
Reconciliation does not start the command again.
An expired Attempt leaves an unknown result for reconciliation and does not prove that the command stopped.

A review entry supplies a rubric and files, with an optional model preset:

```json
{
  "checks": {"quality": {"review": {
    "rubric":"Check the answer for unsupported claims.",
    "files":["answer.md"], "preset":"review"
  }}}
}
```

Galatea captures complete files within the parent's admitted and current read scope.
Galatea saves their exact bytes.
The manifest of paths and digests identifies the checked version.
The existing content limits apply.
Galatea refuses files above the 256 KiB complete-file read limit.

The reviewer gets this snapshot and rubric, without the producer's conversation or private plan.
The producer cannot steer a configured reviewer.
After creation, the producer cannot revise the reviewer's brief.
The producer can still cancel the review.
Ordinary delegated children remain steerable.

The reviewer uses `open` to read the saved content.
The reviewer has no live filesystem access.

The parent must grant `check`, `delegate`, and `open`.
A review preset may select the model, reasoning effort, and a subset of `open`, `status`, and `recall`.
A review preset cannot add file access or change the working directory.
It cannot use `isolated: true`.
The reviewer reads the retained snapshot instead of a workspace copy.

The initial result is pending and unknown.
The child later returns a JSON verdict and reason through its ordinary report.
Runtime attaches the saved version and records the final evidence on the original check Call.
Invalid or unfinished reviews stay unknown.
Waiting releases execution capacity, and restarting resumes the same child and snapshot.
Review judgments remain fallible.

## Delegation

`delegate` accepts `start`, `steer`, and `cancel`.
Start requires `objective`.
Optional `inputs` is text or an object with `text` and `references` (content SHA-256 digests already readable by the parent).
`tools`, `workdir`, `read_scope`, `write_scope`, and a UTC `deadline` can narrow the parent's assignment.
Empty `write_scope` also disables tools marked as writing.

Unless a preset selects another model, children inherit the parent's model.
Children share the root's token budget.
`limits.max_subagents` bounds active children.
Root Session capacity does not count children.

An optional `presets` object supplies named defaults for `delegate.start`:

```json
{"presets":{"review":{"model":"review-model-id","write_scope":[]}}}
```

Each preset accepts `model`, `reasoning_effort`, `tools`, `workdir`, `read_scope`, `write_scope`, and `isolated` (default `false`).
Models use the configured provider endpoint, credentials, `max_tokens`, and context window.
Choose a window that every selected model supports.
Paths are absolute.
Explicit brief fields override defaults.
They cannot exceed parent authority.

With `isolated: true`, delegation copies readable workspace files into `<workdir>/artifacts/galatea/delegates/<call-id>/work/` and maps the child's file scopes there.
The copy omits `.git`, delegation copies, and configured excluded paths.
Galatea refuses links.
A copy has limits of 1 GiB, 100,000 entries, and 64 directory levels.
Cancellation stops the copy.
The parent must have permission to read the source and create the copy.

Other granted resources, such as notes, remain under their inherited scope.

The current shell grants the original whole workspace and is withheld from an isolated child.
Copying does not create a process sandbox.
Completed copies remain for retries and artifact integration.
Remove a copy only after its associated work ends.
Backups do not include workspace files.

Changed preset defaults apply to new children.
Existing assignments retain their recorded binding.

Optional `requirements` names configured checks for the returned work.
The child must have `check` and the selected checker's authority.
Ordinary children run these checks before reporting their results, including failed or missing checks.

With `goal: true`, the child instead pursues the brief through the same goal loop as a root Session.
Its report includes the goal outcome.
A waiting child sends the parent what it needs.
Waiting does not finish the assignment.

Start returns a Call `handle` and child Session identity immediately.
Use that handle with `steer` and `message`, or with `cancel`.
Child replies become sourced messages on the parent.
The final report arrives separately and refers to already delivered replies.

If no guidance or work remains, a natural final response ends an ordinary child.
Deadlines and cancellation produce terminal reports.
Neither report claims verified success.

`steer` may include a `brief` object with updated `objective`, `inputs`, `tools`, `workdir`, `read_scope`, `write_scope`, `requirements`, `goal`, or `deadline`.
Omitted fields stay as recorded.
Scope can only narrow.
A revision cannot remove assigned requirements.
A deadline can only shorten.

A continued brief revision also revises its goal.
`goal: false` clears that goal and returns a cancelled outcome.
The message and revision commit together.
The next request presents the revised assignment.
A retried Call neither creates another child nor reapplies an old revision.

Pausing a parent pauses descendants.
Resuming it preserves independent child pauses.
Parent access changes also narrow descendant access.
A full parent message queue delays child replies without spending Attempts.
Derived results and pending acknowledgements do not consume message capacity.

## Timers

The `timer` tool accepts `schedule` and `cancel`.
`schedule` requires `due` and `text`.
`due` is an ISO 8601 UTC instant that ends in `Z`.
`cancel` requires a returned `handle`.

Scheduling returns immediately.
Runtime records the owed notice and delivers it once when due, including after restart.
A timer does not run a process while the host is stopped.
At the next launch, Runtime delivers overdue notices.

Waiting uses no execution slot and does not call the model.
`status` lists pending completions.

Session cancellation cancels its pending timers.
A paused Session can receive a due notice but cannot act on it until resumed.
Cleanup and portable backup preserve owed notices and their content.

## Notes

Notes default to `notes/` in application data.
`tools.local.notes` can select another absolute directory.
It cannot expose other application data.
File tools expose this directory alongside the workspace.
Galatea creates needed plan directories within granted write scope.
When useful, the agent creates the files.

The plan is `sessions/<session-id>/plan.md`.
`index.md` points to shared notes.
On the first request, after compaction, and after backup restore, Runtime records a bounded presentation of these files when present.
Later file changes do not alter that recorded text.
Each presentation retains exact content references and up to 8 KiB of preview per file.
Files above 256 KiB receive an omission notice and remain readable through `open`.

## Agent Plugins and Skills

At startup, Galatea discovers direct Skills under `skills/`.
Each has a UTF-8 `SKILL.md` with YAML `name` and `description`.
The `skill` tool lists, loads, and reads confined resources.
Changed instructions require reactivation.
Invalid discovered Skills produce notices.
For duplicate names, Galatea keeps the first Skill.

Skills stay in their installed directories.
Loading instructions and reading resources requires no workspace copy or local workspace access.
Shell execution requires the configured sandbox to expose the script and its dependencies.
Loading a Skill grants no filesystem or execution permissions.
See [Packages](tool-interface.md#packages).

`plugins: ["package-name"]` explicitly selects packages under `plugins/`.
Configuration can select at most 64 packages.
Selected manifests must satisfy the supported Agent Plugins format.
Galatea loads their fixed `skills/` component and reports unsupported components.
Activation does not execute package content.
Package content cannot grant authority.

Configure MCP separately.
Galatea does not activate a package's `mcp.json`.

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

Each mount uses exactly one `command` or `url`.
A command can take an `args` array of strings, which defaults to empty.
HTTP mounts reject `args`.
Their HTTP(S) URLs cannot contain embedded credentials or fragments.
Prefixes are unique and contain 1–32 ASCII letters, digits, or underscores.
Tool names become `<prefix>_<server-name>`.

Optional `max_message_bytes` defaults to 4 MiB, `discovery_timeout_ms` to 30,000, and `call_timeout_ms` to 120,000.
These three bounds must be positive integers.
Discovery negotiates MCP revision `2025-11-25` and publishes server tools only.
An incomplete discovery fails the mount.
At most 32 mounts activate.

`writes` defaults to `true`.
For a read-only service, set `writes` to `false`.
If a Session has no write scope, App withholds writing mounts.

HTTP mounts accept `auth: {"env":"TOKEN_ENV"}` or `auth: {"file":"/absolute/token-file"}`.
An HTTP mount permits exactly one auth source.
For each request, App reads the bounded bearer token.
Its source is part of the adapter fingerprint.
Stdio mounts reject `auth` and use their inherited environment.

MCP bearer tokens must contain 1–16,384 visible ASCII characters, from `!` through `~`.
Credential files have a 16,384-byte limit.
App decodes each credential file as UTF-8 and trims surrounding whitespace.

Large registries use the `tools` discovery tool.
Selections retain exact contract keys and apply to following requests.
They cannot add permissions.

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

Completed work releases execution capacity.
Unknown model usage retains its reservation.
An authorized `budget` control can raise a Session's token budget.
`resume` does not bypass that budget.

`max_goal_continuations` bounds automatic continuations after a model turn stops and invalid decisions from current requests with one shared allowance.
Each consumes one unit.
Ordinary tool-result turns and waiting do not consume or replenish it.
When the limit is reached, Runtime pauses work.
`resume` resets the allowance.

A new goal revision also resets the counter, but does not lift an existing pause.
This limit does not measure task progress or bound all model turns.
To bound the wider run, use a token budget or deadline.
Exhaustion never means success.

`limits.max_history_bytes` optionally enables history cleanup.
It accepts a nonnegative byte count.
By default, it is unset.

It counts retained record payloads, excluding durable metadata, notes, and content files.
A pass runs at startup before scheduling begins, and again after execution cleanup at shutdown.
Each pass removes at most 128 eligible payloads.
Protected context and bounded passes can leave usage above the limit.
See [retention](memory.md#retention) for the protection rules.

If no work can produce an uncommitted result, content cleanup can run.
It removes unreferenced bytes and recognized orphan files in bounded passes.
The database records unavailability before files are deleted.
`recall` retains identities, source, outcome, usage, original length, and digest after payload removal, and reports the detail as `unavailable`.

## Store and backup

`Store` owns SQLite and content files.
[Schema.fs](../src/Galatea.Runtime/Schema.fs) contains the complete SQL schema.
SQL structure and stored records must match the current build.
The metadata schema fixes `record_format` at `2`.
At store open, Runtime rejects incompatible schemas before it changes database settings or writes runtime records.
Runtime does not migrate records or supply missing field defaults.

For an incompatible development format, select fresh data.
Preserve the original store.

To inspect a closed store, run this SQLite command:

```sh
sqlite3 /absolute/data/galatea/store/agent.sqlite '.schema'
```

The live database uses WAL.
A copy of `agent.sqlite` alone does not give a consistent backup.
Before you create a portable snapshot, stop the host.
Finish shell commands.
Collect their output.
Then run this command:

```sh
dotnet run --project src/Galatea.App --no-build -- backup /absolute/backup
```

`backup` takes a SQLite snapshot and copies retained content and notes with a SHA-256 manifest.
It refuses running or unresolved shell workers, unread shell output, changed note files, links, and an existing destination.
Avoid editing notes during the snapshot.
The snapshot excludes workspace files, shell workers, configuration, credentials, packages, and user `AGENTS.md`.
If necessary, preserve those items separately.

`restore /absolute/backup` verifies the manifest and database before publishing them in the selected application data directory.
That directory must not already exist.
It installs the bundled credential-free configuration.
If necessary, restore user `AGENTS.md` separately.
Before you resume work, configure the intended providers and tools.

Every restored Session starts paused.
Children inherit the root pause and retain their own controls.
Notes paths follow the restored directory.

Existing Calls keep their recorded bindings.
Runtime does not blindly retry unknown effects.
Pausing still permits adapter reconciliation of existing effects.

Runtime callers can use `Backup.create` and `Backup.restore` directly.
The App command additionally enforces the shell preconditions.
Neither backup path replaces a filesystem backup of the workspace.

## HTTP input

If `inputs.http` is configured, the shared backend enables HTTP.
This applies to both `serve` and automatic startup by a local client:

```json
{"inputs":{"http":{"listen":"http://127.0.0.1:7341/","principals":{"automation":"GALATEA_AUTOMATION_TOKEN"}}}}
```

`principals` maps 1–64 identity names to environment variable names, never raw tokens.
Principal names contain 1–256 UTF-8 bytes and cannot be blank or `operator`.
Environment variable names must be nonempty and contain only ASCII letters, digits, and underscores.
Token values must be distinct, nonblank, and at most 4,096 UTF-8 bytes.
After you rotate credentials, restart the backend.

These principals may use the configured tools and control their own Sessions.
They have no operator authority.

The listener accepts only a loopback IP and root path.
Its HTTP URL cannot contain embedded credentials, a query, or a fragment.
For remote access, place a TLS reverse proxy in front of the listener.

Requests have limits of 1 MiB and 10 seconds.
Responses and event queues have an 8 MiB limit.
`limits.max_clients` also bounds concurrent HTTP requests and event streams, independently of local socket clients.
With no `tools.local.root`, new HTTP Sessions can use notes but receive no local workspace file scope.
The [HTTP protocol](client.md#http-input) uses the same durable admission and history as local clients.
