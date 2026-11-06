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
backend.json              # private endpoint, instance, and access key
host.log
store/agent.sqlite
store/agent.lock
store/content/<sha256>
store/shell-sessions/
store/host-shell-sessions/
```

First launch installs missing bundled configuration and creates a fresh store.
Galatea preserves existing data.
If an existing store has no configuration, startup fails.
Default agent instructions are bundled in the application.

### User instructions

For each model request, App first combines the bundled instructions and working paths.
App then adds the selected application directory's optional `AGENTS.md`.
Finally, App adds readable workspace `AGENTS.md` files in directory order.
This order starts at the configured host read root and ends at the Session's working directory.

By default, the user file is `~/.galatea/AGENTS.md`.
If `GALATEA_HOME` selects another directory, the user file is `$GALATEA_HOME/AGENTS.md`.
Workspace instructions remain subject to host read roots, file exclusions, and link checks.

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
Workspace instructions cannot revise recorded objectives.
This precedence defines intended model behavior.
It does not technically enforce instruction compliance or prevent prompt injection.

Runtime and action adapters enforce configured and Session authority independently of the model's interpretation.
The [tool authority contract](tool-interface.md#authority) defines that execution boundary.

## Commands

Run `galatea --help` for command descriptions, configuration location, and startup requirements.
Run `galatea auth --help` for authentication actions.
Help does not initialize application data or contact a provider.
Commands report failures with the affected configuration or registration path when available.

With no arguments, Galatea runs Runtime and its client in one foreground process.
Interactive input and output select the TUI.
Redirecting either stream selects the script interface, which reads plain lines or JSONL and emits JSONL.
The standalone client uses direct operations; it opens no HTTP listener or discovery record.
Exiting its TUI stops Runtime.

After script EOF, Runtime drains immediately executable work and saves its results before exit.
Work needing input, resources, or recovery produces a nonzero exit status.
A signal or output failure starts shutdown.

`serve` runs a shared host in the foreground until explicitly stopped.
After initialization, it reports readiness, the application directory, and attachment and shutdown instructions on stderr.
`open` connects to an existing shared host, using a TUI or script interface according to stream redirection.
A failed connection does not start a host.
Attached script EOF waits for pending request responses, then disconnects.
Closing attached clients leaves the shared host and accepted work running.

An idle shared host keeps running with no clients.
The obsolete `serve --idle-exit` and `serve --detach` forms fail with a replacement instruction.

Startup fixes configuration and credential sources.
When it authorizes requests, App reads model API-key values.
After you change configuration or the launch environment, restart the host.

Clients can reconnect to saved Session snapshots.

`limits.max_clients` defaults to 32 for requests and separately for event streams.
The backend listens on a loopback address with an automatically selected port.
It publishes `backend.json` after recovery and listener readiness, while holding the store lock.
The record contains its endpoint, instance identity, and generated access key.
Publication restricts the application directory and discovery file to the current user.
Clients validate ownership, access restrictions, and the loopback endpoint before connecting.

Normal shutdown removes that instance's discovery record.

Each event stream has an 8 MiB output queue, including the current write.
A full queue or a write that takes more than ten seconds disconnects that client.
Receipts and queries go only to the requesting connection.
Live notifications go to connected local clients.
No connection replays provisional output.

Plain input starts a new conversation on each `open` invocation.
Its first message includes the client's current directory.
JSON requests must include `workdir` when creating a root Session.
JSON messages with the same `session` selector resume its stored working directory.

Clients set the working directory on each new-Session message before saving or sending it.
When it creates a Session, a message can supply a different absolute `workdir`.
An existing Session keeps its binding.
`tools.local.root` limits host file operations and instruction loading; it does not restrict Session working directories.
See the [new interface contract](client.md#inbound-objects) for the intended admission boundary.

## Top-level configuration

The terminal client saves display and shortcut preferences in `tui.json` in the same application directory.
Change them through `/settings` → Interface.
They apply immediately in that client and load when another client starts.
This file contains no model credentials or backend settings.
Its optional `avatar` field configures client-local 3D presentation at startup.
See [Terminal avatar](avatar.md) for fields, asset paths, and native build requirements.

Settings saves edited backend defaults in `config.json`.
The panel distinguishes saved defaults from active configuration.
It reports when the backend needs a restart.

Changing a Session binding takes effect for that Session without restarting the backend.

`config.json` is a UTF-8 JSON object with a 1 MiB limit.
App rejects duplicate and unknown fields.
`model` is required.
`limits`, `tools`, `sandbox`, `mcp`, `plugins`, `presets`, and `compaction` are optional.
After you change configuration, restart the backend.

```json
{"model":{"kind":"stub"}}
```

The stub echoes user input and does not choose tools.
The terminal UI identifies this demonstration mode and points to Settings.
The standalone script interface reports it on stderr with the configuration path.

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
They cannot add tools or packages, change host access rules, or override backend limits.
A local operator selects the workspace.
This limited configuration does not run project code or establish new authority.

The file may be committed with the project.
Client browsing and sandbox commands can read project configuration.
Sandbox policy controls writes, including `.git` and `.galatea`.
Git hooks and configuration can execute on the host when the user runs Git.
Mount `.git` read-only in the sandbox when model tasks do not require Git metadata writes.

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
| `deepseek-chat` | `key_env` | `https://api.deepseek.com` |
| `deepseek-responses` | `key_env` | `https://api.deepseek.com` |
| `anthropic` | `key_env` | `https://api.anthropic.com/v1` |
| `openai-chatgpt` | `auth_file` | `https://api.openai.com/v1` |

The subscription adapter uses the official Sign in with ChatGPT flow.
Use `galatea auth models` to list models available to the selected account.

API keys come only from the named environment variable.
Subscription adapters use an absolute `auth_file`, defaulting to `chatgpt/default.json` under the selected application directory.
Each file holds one Galatea registration; Codex authentication files are rejected.
The stable host identifier lives separately at `chatgpt/host-id` under that directory.
At activation, subscription adapters bind the credential's principal.
To change accounts, restart Galatea.
Configuration never contains raw credentials.
For API-key providers, `base_url` overrides an HTTP(S) endpoint without embedded credentials, a query, or a fragment.
`openai-chatgpt` requires `https://api.openai.com/v1`.

App rejects unknown `kind` values.
Every real provider requires `model.model`.
The stub uses the fixed model name `stub`.
Only subscription providers accept `auth_file`; only API providers accept `key_env`.

Optional model fields are `max_tokens` (8,192), `context_window` (128,000), `max_concurrent_turns` (4), and `reasoning_effort`.
Token and turn limits must be positive integers.
`max_tokens` must leave room for input in the context window.

Runtime uses it to reserve output tokens before each model request.
API adapters send the configured limit in the dialect's output-token field.
Responses uses `max_output_tokens`; OpenAI Chat uses `max_completion_tokens`; Messages and DeepSeek Chat use `max_tokens`.
`openai-chatgpt` does not send an output limit.

For this adapter, this setting reserves budget and context space but does not cap the response.
Observed usage above the reservation still counts against the root budget.

`capabilities` accepts the following fields:

| field | meaning |
|---|---|
| `image_input` | Optional override of [automatic image capabilities](providers.md#images). Unknown models permit image input; the stub does not. |
| `image_detail_original` | Optional override of model metadata. Unknown models use `high`; original detail requires image input and Responses. |
| `unified_image_budget` | Defaults to `true`. Models with original-detail support use its larger budget for all images; otherwise, high detail applies. |
| `websockets` | `openai-responses` defaults to `true`; `openai-chatgpt` defaults to `false`. `deepseek-responses` requires `false`; non-Responses dialects reject this field. |
| `adaptive_thinking` | Messages defaults to `false`, which omits `thinking`. Set `true` only for models supporting adaptive thinking. Other dialects reject this field. |
| `parallel_tool_calls` | Enable parallel tool generation where supported. |
| `strict_schema` | Enable strict tool schemas under the [provider eligibility rules](providers.md#dialects). |
| `reasoning_replay` | Accepts `none`, `same_model`, or `always` for optional replay. Current tool loops follow the [dialect replay rules](providers.md#envelope-validity). |
| `reasoning_field` | Chat replay field: `reasoning` or `reasoning_content`. DeepSeek Chat requires and defaults to `reasoning_content`. |
| `reasoning_summary` | OpenAI Responses: `auto`, `concise`, `detailed`, or `none`. Messages: `summarized` or `none`. Chat: a displayable field name or `none`. |

OpenAI Chat Completions sends developer instructions and explicitly sets `parallel_tool_calls` when tools exist.
It omits empty tool catalogs.
OpenAI Chat Completions defaults to conservative capabilities.
Its reasoning replay requires a field name.
Messages reasoning replay controls retained thinking, independently of `adaptive_thinking` generation.
Responses and Messages enable parallel tools by default.
OpenAI Responses and Messages enable strict schemas by default, with optional reasoning replay restricted to the same model.
If strict mode preserves the tool's original schema, the adapter can use it.

OpenAI Responses defaults to `auto`; Messages defaults to `summarized`.
The legacy `summary` value remains an alias for those defaults.
DeepSeek Responses accepts only `none` for `reasoning_summary`; returned plaintext thinking still reaches the display.
DeepSeek Chat defaults to `reasoning_content` for display.

The [DeepSeek replay rules](providers.md#envelope-validity) retain thinking required for tool use even when optional replay is disabled.
DeepSeek kinds reject `strict_schema: true` and `parallel_tool_calls: false`.
For DeepSeek Chat, `reasoning_effort: none` sends `thinking.type: disabled`.
Select a DeepSeek kind explicitly when replacing an OpenAI endpoint; changing only `base_url` preserves OpenAI semantics.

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
| `threshold_tokens` | `min(floor(0.75 × C), C − O)` | positive and at most `C − O` |

Here, `C` is `model.context_window`, and `O` is `model.max_tokens`.
Summaries use model output and content limits; no separate summary-length setting applies.
[Request fit](memory.md#request-fit) defines summary bounds and original-message retention.
Remove obsolete `compaction` fields: `model`, `context_window`, `keep_recent_turns`, and `max_summary_bytes`.
Configuration loading rejects these fields with a replacement instruction.
Summaries use the Session model and its request settings.

Runtime summarizes the latest complete history prefix before unconsumed guidance and tool results.
After generating the summary, Runtime retains complete original user messages from that prefix within the remaining retention target.
These messages retain their existing identities and contents.
Pending results and their native calls remain outside the summarized prefix.
The summary request must fit the model window.
The candidate must reduce input and leave room for reserved output.
Optional original messages cannot refill the request above the trigger threshold.

When a batch is too large, fitting messages wait for successive turns.
If an accepted message cannot fit alone, the Session pauses and identifies that message.
The message and subsequent guidance remain pending until explicit user action.
Runtime does not cut instructions, presentations, or native tool pairs to make room.

`compact` also requests compaction.
Without an eligible prefix, a manual request reports unchanged context.
A failed summary preserves the previous context and pauses execution.
Interrupted summaries require explicit resume; Runtime does not replay them automatically.
See [Context and memory](memory.md#compaction) for the lifecycle.

## Docker Sandbox and local tools

Ordinary model workspace commands require a configured sandbox.
Without `sandbox`, these commands remain unavailable unless explicitly approved through optional host execution.
Retained content remains readable through `open`.
An activated sandbox provides `shell` and `view_image`.
Install `head` for the Docker filesystem reader.
Image support follows [model metadata and optional overrides](providers.md#images).
SkiaSharp and its native CPU libraries are restored with the application for decoding and resizing.
The [tool interface](tool-interface.md#image-tool) defines image arguments, limits, and failure behavior.
Use shell commands for edits, including `git apply --no-index` when Git is installed.

New Sessions select activated tools and use the requested working directory.
`tools.local.root` sets an absolute ceiling for host client reads and workspace instructions.
Without a configured root, client file operations use the selected directory as their boundary.
Workspace instructions instead use the root Session working directory selected by the user.
A child working directory cannot expand that instruction boundary.

`tools.local.enabled: false` disables client workspace file operations and workspace instruction loading.
These host settings do not control shell availability or sandbox permissions.

`excluded` lists absolute paths for host reads, including client browsing and workspace instructions.
Host workspace reads also exclude the application data directory and refuse links.
These settings do not restrict commands inside the sandbox.
Configure command filesystem and network permissions in Docker Sandbox.

A `bind` control can change a Session's selected tools within the activated catalog.
Child tool selections remain limited by the parent's current selection.
Read-only command execution requires a read-only execution environment.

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
Its configured `workspace` identifies the mounted workspace.
Host file roots do not determine shell availability.
The sandbox workspace must not overlap application data.
Activation rejects links in either directory path, including ancestor directories, before invoking the sandbox CLI.
Activation verifies the existing `shell` sandbox and policy through the configured CLI.

Galatea does not create a sandbox.

Activation runs `sbx version`, `sbx ls --json`, and `sbx policy ls <name> --json`.
The selected name must match exactly one sandbox row.
That row must identify the `shell` agent and a nonblank status.
Its mounted workspace must match the configured workspace.
The activated binding retains the CLI path, sandbox name, workspace, and canonical policy digest.

Before a new Docker shell launch, App checks the policy digest again.
If the digest differs from the activated binding, App refuses the launch.

Production requires Linux or Android with `/usr/bin/setsid`.
From WSL, configuration can select a Windows `sbx.exe`.
Workspace paths remain Linux paths.

Runtime checks shell selection against both admitted and current Session settings.
See [Durable shell](shell.md).

### Task resource scope

Use a fixed Docker Sandbox scope for each task's commands.
Docker's microVM boundary enforces directory mounts and network rules; Galatea does not implement a second command sandbox.
The backend binds one pre-created sandbox. All Sessions using that backend share its resource scope.
Different Session directories do not create separate permission boundaries.
For tasks requiring different authority, use separate backend instances, application data directories, and sandboxes.

Before starting the backend, configure the required host directory mounts and network destinations.
Additional directories can be writable or read-only; they need not belong to the primary project.
For example, create a sandbox with a writable project and read-only reference material:

```sh
sbx create --name task-sandbox shell /work/project /srv/reference:ro
```

Configure destination access through Docker's sandbox-scoped policy controls.
See Docker's [workspace options](https://docs.docker.com/ai/sandboxes/usage/#multiple-workspaces) and [policy reference](https://docs.docker.com/reference/cli/sbx/policy/).
Keep backend programs and application data outside writable mounts. Do not expose credentials through mounted directories unless authorized.

When a task needs different resources, stop its work and verify that commands inside Docker have ended.
Stopping the local command client does not establish that condition.
Reconfigure the sandbox outside the model's command channel, then restart the backend with that binding.
Mount changes require sandbox recreation; preserve required VM files before removing the old sandbox.
See Docker's [environment update contract](https://docs.docker.com/ai/sandboxes/configuration/environment-files/#update-an-environment).
Galatea refuses new launches when the activated policy digest changes; this check does not revoke already-running commands.

### Tool authorization

`tools.approval` selects `model` or `user`; the default is `model`.
Model mode reviews actions with the Session's selected model and consumes additional provider tokens.
User mode waits for a linked answer through the Question panel or `answer` client operation.
The stub provider cannot approve model reviews; use a real provider or user mode.
Reviewer failure never grants execution or silently switches modes.

`tools.authorization` maps activated tool names to these policies:

| value | behavior |
|---|---|
| `allow` | Use the adapter's configured authority without an additional general review. |
| `deny` | Refuse calls before adapter execution. |
| `call` | Review every invocation and its exact arguments. |
| `task` | Request reusable root-task authority for the complete configured tool boundary. |

Built-in tools default to `allow`; MCP tools default to `call`.
Unknown or unavailable tool names prevent backend activation. Duplicate keys and unsupported policy values are rejected.
Shell permits only `allow` and `deny`; `allow` retains its separate host-action approval.
`ask_user` also permits only `allow` and `deny`; its own answer must remain separate from authorization.
Task authority covers all valid calls to that configured tool, including child calls, until root Stop, root Close, or backend restart.
It grants no additional Docker resources or narrower service restrictions.
See [tool authority](tool-interface.md#tool-authorization) for scope, inheritance, and reuse checks.

```json
{
  "model": {"kind":"stub"},
  "tools": {
    "approval":"user",
    "authorization":{"shell":"allow"}
  }
}
```

`tools.host_approval` and `tools.host_review` remain aliases for `tools.approval` and `tools.review`.
Specifying an alias together with its current setting is rejected.
These settings are backend-only; workspace configuration cannot grant authority.

`tools.review` configures model-review budgets; manual approval does not use these settings.
All fields require positive integers. Unknown fields are rejected.

| field | default | meaning |
|---|---|---|
| `max_attempts` | `3` | Initial review plus evidence refreshes; ordinary inspections do not consume attempts. |
| `timeout_ms` | `90000` | Shared review duration, also bounded by the invocation deadline. |
| `max_tokens` | `262144` | Sum of estimated input tokens plus maximum output allowances reserved before provider requests. |

Time and token budgets do not reset on retries.
Budget exhaustion reports an incomplete review and prevents execution.

### Optional host execution

`tools.host_execution` defaults to `false`.
When enabled, `shell.run` accepts `target: "host"` for approval and execution in one invocation.
This backend setting exposes host operations subject to [shared review](tool-interface.md#shared-review).
User mode requires an explicit `Approve once` answer; host authority is never reusable across commands.

```json
{
  "model": {"kind":"stub"},
  "tools": {"host_execution":true}
}
```

Host commands require explicit `permissions: {"unrestricted": true}` and run through `/bin/sh -c`.
They use backend account permissions and inherited environment. Docker and `tools.local` restrictions do not apply.
The backend machine can differ from the terminal client's machine.
In WSL, host execution means the Linux backend environment, not an automatic Windows desktop execution target.

Host execution uses the same Linux process-owner requirements as the durable shell.
Without Docker, only approved host commands can start; ordinary `run` remains unavailable and `view_image` is not offered.
A Docker error never triggers automatic host execution.
See [host execution](shell.md#host-execution) for request fields, approval expiration, and control restrictions.

Remove `tools.result_window_ms` from configuration.
Loading rejects this obsolete field.
Runtime waits for every tool invocation from the response to have an initial result before the next model request.
New messages remain accepted and saved during that wait.
[Long operations](tool-interface.md#long-operations) defines explicit operation handles.

`tools.inline_result_bytes` defaults to 16,384 and must be positive.
App saves larger text results by reference.
`open` reads their full content.

## Session execution settings

Use a `bind` control to change a Session's model, reasoning effort, working directory, or tools between model requests.
For example:

```json
{"kind":"control","id":"model-1","session":"main","control":"bind","model":"another-model","reasoning_effort":"high"}
```

The selected model uses the configured provider.
The Session saves these settings, including an explicit cleared reasoning override, across restart.
Configuration defaults apply to new Sessions.

Working directories must be absolute existing directories on the host.
A binding cannot select tools absent from the activated catalog.
To restrict a task, select only its required tools.
Filesystem and service permissions remain properties of the execution environment.
Notes use the same sandbox boundary as other workspace files.
See the [client protocol](client.md#inbound-objects) for partial updates and redelivery.

## Delegation

`delegate` accepts `start`, `send`, `followup`, `status`, `wait`, and `cancel`.
Start requires `objective`.
Optional `inputs` is text or an object with `text` and `references` (shared retained content SHA-256 digests).
`tools` selects a subset of the parent's tools; `workdir` selects a directory without granting additional execution rights.

Unless a preset selects another model, children inherit the parent's model.
Children share the root's token budget.
`limits.max_subagents` bounds active children.
Root Session capacity does not count children.

An optional `presets` object supplies named defaults for `delegate.start`:

```json
{"presets":{"review":{"model":"review-model-id","tools":["open"]}}}
```

Each preset accepts `model`, `reasoning_effort`, `tools`, and `workdir`.
Unknown fields are rejected, including the removed `isolated` option.
Models use the configured provider endpoint, credentials, `max_tokens`, and context window.
Choose a window that every selected model supports.

Paths are absolute.
Explicit brief fields override defaults.
They cannot exceed parent authority.

Children use the selected directory directly.
The parent coordinates writes to shared files under the [delegation rules](subagents.md#scope).
The shell requires authority over its full configured workspace.

Changed preset defaults apply to new children.
Existing assignments retain their recorded binding.

The child selects ordinary tools for tests and reviews within its authority.
The tool rejects obsolete `requirements` and `deadline` fields.

With `goal: true`, the child pursues the brief through the same goal loop as a root Session.
Its report includes the goal outcome.
A waiting child sends the parent what it needs.
Waiting does not finish the assignment.

Start returns the child Session ID and originating invocation.
Later operations use `target` with that Session ID.
`send` also accepts the caller's parent Session ID.
`send` and `followup` require a `message`.
An ordinary `send` saves context without starting an idle recipient.
`followup` authorizes a fresh task or joins the child's current task.

Completion leaves the child Session open for another task.
Explicit close rejects further messages.
The final notification references retained output; ordinary commentary stays in the child unless explicitly sent.

A follow-up can include `goal_change` with `action` and `expected_revision`.
Actions are `set`, `clear`, and `reactivate`; `set` also requires `objective`.
A never-assigned Goal has revision zero; clearing preserves a revision marker.
A conflict rejects both the message and Goal change.

`status` returns `goal_revision`, execution state, and bounded active invocation IDs.
`wait` accepts `timeout_ms` from 1 to 60,000, with a default of 30,000.
It waits for messages or child changes without occupying execution capacity.

Explicit sends fail when the recipient inbox is full.
Each child execution reserves one final-notification slot before admission.
Completion converts that reservation to a saved notification in the same transaction.
Messages do not clear independent pause, restart suspension, or resource limits.
[Delegation](subagents.md) defines cancellation, report sources, and reuse.

## Notes

Notes default to `notes/` in application data.
`tools.local.notes` can select another absolute directory.
It cannot expose other application data.
Galatea creates the configured notes directory at startup and includes it in backups.
For model access, configure `tools.local.notes` inside the sandbox workspace.
The default application-data notes remain preserved but are inaccessible to sandbox commands.
Galatea does not mount application data into the sandbox.
The model creates and edits accessible notes through shell.

The suggested plan is `plan-<session-id>.md`.
`index.md` points to shared notes.
Request instructions include these paths only when notes are inside the sandbox workspace and the Session can use shell.
Sandbox policy can further restrict access.
Each read records its observed content; later file changes do not rewrite that observation.

## Agent Plugins and Skills

At startup, Galatea discovers direct Skills under `skills/`.
Each has a UTF-8 `SKILL.md` with YAML `name` and `description`.
The `skill` tool lists, loads, and reads confined resources.
Changed instructions require reactivation.
Invalid discovered Skills produce notices.
For duplicate names, Galatea keeps the first Skill.

Skills stay in their installed directories.
Loading instructions and reading resources requires no local workspace access.
Ordinary shell execution requires the configured sandbox to expose the script and its dependencies.
Explicitly approved host execution can instead use dependencies available to the backend account.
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

MCP setup responds to host cancellation.
Failed setup waits up to five seconds for its client cleanup.
Host shutdown separately gives registered MCP and shell cleanup attempts one five-second interval.
Cleanup failures appear with the original startup or execution failure.
An expired cleanup wait reports unknown resource state; it does not prove that a process stopped.

Discovery negotiates MCP revision `2025-11-25` and publishes server tools only.
An incomplete discovery leaves that mount unavailable and records its reason in the capability catalog.
`required` defaults to `false`.
If `required` is `true`, failed discovery prevents host startup.
Other optional mount failures leave local operations available.

At most 32 mounts activate.
After startup, a mount whose connection closes reconnects on its next call.

Root and child Sessions can select activated MCP tools.
Tool selection does not change the service's credentials or resource permissions.
The [MCP contract](tool-interface.md#mcp-discovery) defines their service boundary.

HTTP mounts accept `auth: {"env":"TOKEN_ENV"}` or `auth: {"file":"/absolute/token-file"}`.
An HTTP mount permits exactly one auth source.
For each request, App reads the bounded bearer token.
The mount configuration fixes its credential source for this host.
Stdio mounts reject `auth` and use their inherited environment.

MCP bearer tokens must contain 1–16,384 visible ASCII characters, from `!` through `~`.
Credential files have a 16,384-byte limit.
App decodes each credential file as UTF-8 and trims surrounding whitespace.

Each model request includes all configured tools currently available within the Session's authority.
Tool declarations count toward request size and provider limits.

## Limits

The optional `limits` object accepts positive integers:

| field | default |
|---|---|
| `max_running_calls` | 16 |
| `max_pending_inputs` | 128 |
| `max_root_sessions` | 128 |
| `max_clients` | 32 |
| `max_subagents` | 8 |
| `max_output_repairs` | 3 |
| `max_goal_continuations` | 5 |
| `operation_timeout_ms` | 120,000 |
| `max_provider_response_bytes` | 4,194,304 |
| `max_model_envelope_bytes` | 262,144 |

Each parsed model response permits at most 32 items and 32 content parts in total.
Its aggregate limits are 65,536 inline UTF-8 bytes, 64 MiB of referenced content, and 4,096 preview bytes.
These fixed content limits also apply to ordinary message content.
[Provider boundary](providers.md) defines the counted components and overflow behavior.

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
To bound token use across the run, configure a token budget.
Exhaustion never means success.

`limits.max_history_bytes` optionally enables history cleanup.
It accepts a nonnegative byte count.
By default, it is unset.

It counts retained record payloads, excluding durable metadata, notes, and content files.
A pass runs at startup before scheduling begins, and again after execution cleanup at shutdown.
Each pass removes at most 128 eligible payloads.

During operation, the scheduler continues payload passes until usage meets the limit or no eligible payload remains.
It yields between batches and checks again after one minute.
Protected context can leave usage above the limit.
The host reports changes to that condition, including recovery, and sends its current state when clients connect.
See [retention](memory.md#retention) for the protection rules.

Content cleanup also runs online, independently of the history payload limit.
Each pass removes at most 128 unreferenced content objects or recognized orphan files.
The scheduler yields between full batches and checks again after one minute.
Unfinished Calls, useful pending input, compaction requests, and active content preparation defer content collection.
Pending capture tokens protect their content after preparation finishes.
The database records unavailability before files are deleted.
Retention keeps record identities and diagnostic metadata after payload removal.
History reads report removed detail as `unavailable`.

`limits.max_content_bytes` optionally limits the total bytes of available content objects.
It accepts a nonnegative byte count and defaults to unset.
Repeated references to the same digest count once.
Runtime checks capacity before writing new content; existing available objects remain reusable.
Message captures fail explicitly when new bytes would exceed the limit.
Tool observations retain their result identity and report unavailable content when capture fails.
Lowering the limit does not discard protected data; additional content must fit before storage resumes.
This limit excludes database files, metadata, notes, staging files, and unavailable files awaiting deletion.

## Store and backup

Portable backup preserves unknown observations and available local execution evidence.

`Store` owns SQLite and content files.
[Schema.fs](../src/Galatea.Runtime/Schema.fs) contains the complete SQL schema.
SQL structure and stored records must match the current build.
At store open, Runtime checks SQL structure and the store format version before changing database settings or writing runtime records.

Runtime validates serialized records when reading them. Malformed records cause a store failure.
Validated identities and content values pass through their constructors during decoding. Text lengths are recomputed from the saved text.

Store format 10 covers SQL structure, stored records, and their codecs.
[Store compatibility](../AGENTS.md#store-compatibility) defines when development changes require a new version.
Runtime does not migrate records or supply missing field defaults.

Runtime owns transactions and content locks. App accesses store operations through the public API.
Expected contract rejections return errors. Unexpected transaction exceptions raise `StoreFailure`, preserve their cause, and stop dispatch.

For an incompatible development format, select fresh data.
Preserve the original store.

To inspect a closed store, run this SQLite command:

```sh
sqlite3 -readonly /absolute/data/galatea/store/agent.sqlite '.schema'
```

The same schema supports cross-Session inspection with SQLite queries; no history export or second canonical history is required.
A sandbox command needs an explicit read-only mount before it can inspect host history.
Mount only the required store data; keep authentication files and host control credentials outside that mount.
The read-only setting belongs to the execution environment, not merely a command-line flag.

The live database uses WAL.
A copy of `agent.sqlite` alone does not give a consistent backup.
Before you create a portable snapshot, stop the host.
The backup command must obtain exclusive access to retained worker evidence.
Run this command:

```sh
dotnet run --project src/Galatea.App --no-build -- backup /absolute/backup
```

`backup` takes a SQLite snapshot and copies retained content, notes, and available shell evidence with a SHA-256 manifest.
The manifest contains the notes root and file entries, without a separate format number.
It refuses active local evidence writers, changed source files, links, and an existing destination.
Historical unknown outcomes and unread saved output do not prevent backup.

Evidence is archived under `store/evidence/`; it is never restored as a live shell handle.
`availability.json` records missing evidence roots. Only manifest-listed files are available after restore.

Avoid editing notes during the snapshot.
The snapshot excludes workspace files, live processes, configuration, credentials, packages, and user `AGENTS.md`.
After backup, the command reports its destination and the excluded data.
If necessary, preserve those items separately.

`restore /absolute/backup` verifies the manifest and database before publishing them in the selected application data directory.
That directory must not already exist.
It installs the bundled credential-free configuration.
If necessary, restore user `AGENTS.md` separately.
Before you resume work, configure the intended providers and tools.

Every restored Session starts paused.
After restore, the command reports the destination, paused state, and required provider and tool configuration.
Children inherit the root pause and retain their own controls.
Notes paths follow the restored directory.

Existing Calls keep their recorded bindings.
Runtime does not replay interrupted external operations.
Unknown outcomes remain saved; subsequent inspection is a new authorized action.

Runtime callers can use `Backup.create` and `Backup.restore` directly.
The App command additionally locks local worker evidence and includes it through `Backup.createWithEvidence`.
Neither backup path replaces a filesystem backup of the workspace.
