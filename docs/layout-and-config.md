# Layout and configuration

This document is the reference for the agent directory, command options,
configuration fields, limits, store, and backup format. Start with
[README.md](../README.md) for a first run. Read [Architecture](../ARCHITECTURE.md)
for the Event, Decision, Operation, and Attempt terms used below.

## Agent directory

`--agent` selects one existing absolute or relative directory. Galatea resolves
it to an absolute path. This is the agent-owned layout:

```text
<agent>/
  config.json
  seed.md
  skills/                         optional direct Agent Skills packages
    <skill>/SKILL.md
  plugins/                        optional selected Agent Plugins packages
    <package>/plugin.json
    <package>/skills/<skill>/SKILL.md
  store/                          created by `create`
    agent.sqlite
    agent.lock
    content/<sha256>
    shell-sessions/
    views/profile.md
    views/goals.md
    views/memory.md
```

Configuration may explicitly authorize resources outside this directory:
credential files, a local workspace and sandbox, MCP commands or URLs, and peer
agent directories. Their owning sections below define those boundaries.

`config.json` is strict UTF-8 JSON, at most 1 MiB, with unique recognized
fields. `seed.md` is strict UTF-8 and initializes the profile during `create`.
The seed is not reread by `open` or `serve`.

`AgentActivation` validates the directory, configuration, resolved limits,
selected plugins, and Docker Sandbox binding before the store opens.
Activation errors stop startup. Package and Skill notices are emitted as
bounded startup JSON.

## Commands

```sh
dotnet run --project src/Galatea.App -- create --agent <agent-directory>
dotnet run --project src/Galatea.App -- open --agent <agent-directory>
dotnet run --project src/Galatea.App -- serve --agent <agent-directory>
```

`create` creates the store and default thread. `open` drains current work and
stdin, then closes after EOF. `serve` keeps scheduling reminders, recovery, and
other durable work after stdin disconnects.

`create` accepts an optional initial working directory:

```sh
--cwd <absolute-path>
```

When omitted, the default thread starts in the process working directory.
`create` does not accept `--thread` or `--new-thread`.

`open` and `serve` accept at most one thread selection:

```sh
--thread <thread-id>
--new-thread
```

`--cwd <absolute-path>` sets the selected thread's working directory. With a
new thread it becomes the initial value. With the default or an explicitly
selected existing thread, it updates the thread before its startup Event.

## Top-level configuration

The recognized top-level fields are:

| field | required | meaning |
|---|---|---|
| `model` | yes | one model provider |
| `sandbox` | when Docker shell is enabled | verified Docker Sandbox binding |
| `plugins` | no | selected package directory names |
| `tools` | no | Skills, local tools, subagents, and MCP mounts |
| `peers` | no | persistent-agent aliases |
| `limits` | no | limits on content, context, incomplete work, and concurrency |

The committed example uses the deterministic provider:

```json
{
  "model": { "kind": "stub" },
  "tools": {
    "skills": true,
    "mcp": []
  }
}
```

## Model providers

API-key providers use:

```json
{
  "model": {
    "kind": "openai-responses",
    "model": "<model-name>",
    "base_url": "https://api.openai.com/v1",
    "key_env": "OPENAI_API_KEY",
    "max_tokens": 8192,
    "reasoning_effort": "high"
  }
}
```

`kind` may be `openai-chat`, `openai-responses`, or `anthropic`. `model` and
`key_env` are required. `base_url`, `max_tokens`, and `reasoning_effort` are
optional, except Anthropic requires `max_tokens`. The configuration contains an
environment-variable name, not the credential value. `key_env` may contain
only ASCII letters, digits, and underscores. `base_url` accepts an absolute
HTTP or HTTPS URL. Use HTTP only for a trusted loopback endpoint because
provider requests carry the selected credential.

When `base_url` is omitted, OpenAI kinds use `https://api.openai.com/v1` and
Anthropic uses `https://api.anthropic.com`. `reasoning_effort` is a nonblank,
provider-specific value sent with the request.

ChatGPT/Codex providers use:

```json
{
  "model": {
    "kind": "openai-chatgpt",
    "model": "<model-name>",
    "auth_file": "/absolute/path/to/auth.json",
    "reasoning_effort": "high"
  }
}
```

`kind` may be `openai-chatgpt` or `openai-chatgpt-lite`. `auth_file` is an
optional absolute path. When omitted, the adapter uses `auth.json` under
`CODEX_HOME`, or `.codex/auth.json` under the user profile when `CODEX_HOME` is
unset. Token refresh atomically replaces the selected file. The file must be
writable, and only one process may write it while Galatea runs.
`reasoning_effort` is optional. For the two ChatGPT kinds, `ultra` is sent to
the backend as `max`.

The stub accepts only `{ "kind": "stub" }`.

## Docker Sandbox and local tools

Local file access and the durable shell share one path authority:

```json
{
  "sandbox": {
    "cli": "/usr/bin/sbx",
    "name": "galatea-work",
    "workspace": "/absolute/workspace"
  },
  "tools": {
    "local": {
      "root": "/absolute/workspace",
      "exclude": ["/absolute/workspace/private"],
      "files": true,
      "shell": { "kind": "docker-sandbox" }
    }
  }
}
```

`root`, `workspace`, `cli`, and every excluded path are absolute. `root` must
exist. Up to 64 excluded paths are accepted. The agent store is excluded
automatically. `files` defaults to `true`. Omitting `shell` leaves only the
configured file tools.

The sandbox `name` is 2 to 64 ASCII letters, digits, hyphens, or periods. It
starts with a letter or digit; `default` is reserved.

On WSL, `cli` may name the Windows installation directly, for example
`/mnt/c/Users/<windows-user>/AppData/Local/DockerSandboxes/bin/sbx.exe`. Keep
`root` and `workspace` as Linux paths. When that CLI reports the workspace as
`\\wsl.localhost\<WSL_DISTRO_NAME>\...`, activation resolves it to the same
Linux directory before comparing the binding.

Enabling `shell` requires `sandbox`, and `sandbox.workspace` must equal
`tools.local.root`. The CLI must be the existing standalone `sbx` executable.
The selected sandbox must already exist with Docker's `shell` agent and the
exact workspace mount. The agent directory and workspace must not overlap.

The host validates the binding with `sbx version`, `sbx ls --json`, and
`sbx policy ls <name> --json`. The binding and canonical policy digest become
part of the shell capability fingerprint. Each new command rechecks the policy
digest before Galatea creates its launch plan.

## Agent Plugins and Skills

Select Agent Plugins packages by directory name:

```json
{
  "plugins": ["research-tools", "writing-style"],
  "tools": { "skills": true }
}
```

Each selected directory is `<agent>/plugins/<name>/`. It contains a valid Agent
Plugins 1.0.0 `plugin.json`. Galatea records the manifest digest and activates
valid Agent Skills below the fixed `skills/` component. Package failures stop
activation; unsupported or invalid optional components and invalid individual
Skills produce startup notices.

A minimal manifest is:

```json
{
  "$schema": "https://agent-plugins.org/schemas/1.0.0/plugin.schema.json",
  "name": "research-tools"
}
```

At most 128 distinct plugins may be selected. Both the configured directory
selection and manifest `name` use the Agent Plugins package-name syntax: 1 to
64 lowercase ASCII letters, digits, dots, or hyphens, beginning and ending with
a letter or digit, with no `--` or `..`.
The selection chooses the local directory. The manifest name is the portable
package identity, so the two values may differ.

Galatea currently activates only the plugin's fixed `skills/` component. A
plugin `mcp.json` is not mounted; its presence produces a startup notice.
Configure MCP servers explicitly under `tools.mcp`.

`tools.skills` defaults to `true`. It controls direct packages under
`<agent>/skills/`; selected plugin Skills remain active when it is `false`. A
valid immediate child contains `SKILL.md` with Agent Skills YAML frontmatter.
The `name` equals the directory name and uses lowercase ASCII letters, digits,
and single hyphens. `description` is nonblank and at most 1024 characters.
Optional `license`, `compatibility`, `metadata`, and `allowed-tools` fields are
validated by the Skill parser.

The activated `skill` tool lists packages, loads the exact activated
`SKILL.md`, and loads bounded confined resource files below the package root.
Links in package roots, instruction files, and traversed resource paths are
rejected. Duplicate Skill names keep the first activation and produce a notice.

## Scratch subagents

```json
{
  "tools": {
    "subagents": {
      "environment": "You are a focused reviewer.",
      "working_directory": "/absolute/workspace",
      "tools": ["open", "search"]
    }
  }
}
```

`environment` and `working_directory` are required. The environment is
nonblank; the working directory is an existing absolute directory. `tools` is
an optional unique list of at most 128 tool names that must be available during
activation. It defines the largest set available to a child; each start request
selects a subset. Reply and continuation capabilities are supplied by the
subagent host.

## Persistent peers

```json
{
  "peers": {
    "reviewer": {
      "agent": "/absolute/agents/reviewer"
    }
  }
}
```

Each alias is 1 through 64 ASCII letters, digits, underscores, or hyphens. Up
to 64 peers may be configured. Each `agent` value is an absolute path to a
created agent directory. Sender activation binds the receiver identity, default
thread, and effective delivery limits into the `message` capability
fingerprint.

## MCP mounts

One stdio mount:

```json
{
  "tools": {
    "mcp": [
      {
        "prefix": "repo",
        "discovery_timeout_ms": 10000,
        "call_timeout_ms": 60000,
        "transport": {
          "kind": "stdio",
          "command": "/absolute/path/to/server",
          "arguments": ["--root", "/absolute/workspace"],
          "max_message_bytes": 1048576
        }
      }
    ]
  }
}
```

One Streamable HTTP mount:

```json
{
  "tools": {
    "mcp": [
      {
        "prefix": "remote",
        "discovery_timeout_ms": 10000,
        "call_timeout_ms": 60000,
        "transport": {
          "kind": "http",
          "url": "https://example.test/mcp",
          "max_response_bytes": 8388608
        }
      }
    ]
  }
}
```

Timeouts and byte limits are positive integers. Stdio accepts at most 64
nonblank arguments. HTTP requires an absolute `http` or `https` URL. Prefixes
are nonblank and unique. A discovered server tool `name` is published as
`<prefix>_name`; the result must match `[a-zA-Z0-9_-]{1,64}`. Discovery
negotiates MCP revision `2025-11-25` and rejects an incomplete mount atomically.

## Limits

All configured limits are positive whole numbers. Defaults are:

| field | default | bounds |
|---|---:|---|
| `max_inline_bytes` | 65,536 | one inline UTF-8 value |
| `max_referenced_bytes` | 67,108,864 | one referenced content object |
| `max_input_bytes` | 65,536 | one console input line |
| `max_provider_response_bytes` | 8,388,608 | one provider response |
| `max_model_envelope_bytes` | 16,777,216 | retained neutral provider evidence |
| `model_attempt_ms` | 600,000 | one model Attempt wait |
| `operation_attempt_ms` | 600,000 | one capability Attempt wait |
| `max_pending_events` | 128 | model Events not yet handled and reserved capability-result Events |
| `max_active_operations` | 512 | capability Operations not yet complete |
| `max_reminders` | 64 | incomplete Operations that reserve reminder slots |
| `max_subagents` | 8 | running scratch agents |
| `max_concurrent_calls` | 8 | calls started in one scheduler wave |
| `max_tools` | 256 | configured MCP mounts and total tools in the active registry |
| `max_cadence_steps` | 256 | transitions in one host drain cycle |
| `max_context_bytes` | 8,388,608 | one estimated model context |
| `max_history_facts` | 256 | recent facts considered for context |
| `max_history_bytes` | unset | retained Event and capability-Operation content bytes |
| `max_actions` | 64 | state changes and calls in one Decision |
| `max_goals` | 64 | current goals |
| `max_memories` | 256 | current memories |

`max_input_bytes` is at most `max_inline_bytes`. `max_inline_bytes` must also be
large enough for the built-in runtime instruction and Decision format;
activation reports the required minimum when it is too small. `max_reminders`
is at most `max_active_operations`. Array-backed byte limits fit the runtime
array limit. `max_tools` separately caps the configured MCP mount count and the
total tool count in the active registry.

Limits on incomplete work are admission bounds, not lifetime task quotas. An
Operation releases active capacity when it becomes `Settled`.
`max_cadence_steps` returns control to the host loop; `serve` continues with
later drain cycles.

## Store and backup

Runtime generates the SQLite schema from the F# row records, validates it
exactly when opening the store, and does not migrate it. A mismatch stops
activation.

Backup and restore are host APIs in `Galatea.Runtime`; the shipped CLI exposes
only `create`, `open`, and `serve`. The call order is:

```fsharp
BackupLimits.tryCreate
    maximumDatabaseBytes
    maximumContentObjects
    maximumContentObjectBytes
    maximumTotalContentBytes
    maximumManifestBytes

Backup.create limits openStore backupDirectory
Backup.restore limits backupDirectory newStoreDirectory
```

`BackupLimits.tryCreate` validates operator-selected artifact bounds.
`Backup.create` returns `Result<unit, BackupError>`. `Backup.restore` returns an
opened `AgentStore` on success; the caller owns and disposes that store. Both
directory arguments may be absolute or relative, but Runtime normalizes them
before checking overlap and existence.

`Galatea.Runtime.Backup.create` writes a new backup directory containing:

```text
manifest.json
agent.sqlite
content/<digest>
```

`Backup.restore` validates the manifest and database digest, exact SQLite
schema, SQLite integrity and foreign keys, current agent identity, registered
content metadata, and content-file digests before publishing a new store
directory. Source and destination may not overlap, and the destination must be
absent.

The backup covers Runtime state and registered content. Agent configuration,
seed material, packages, and credential sources belong to the deployment and
are copied under its policy. Generated views can be rebuilt from SQLite.

`store/shell-sessions/` contains running adapter state and is outside this
portable backup. Before `Backup.create`, stop the scheduler and recovery loop.
Every shell session must be terminal with `ownership_complete`, every shell
Operation must be `Settled`, and no shell I/O may remain in progress. The caller
is responsible for establishing this stopped state. Other unfinished Runtime
work remains in SQLite and follows its normal recovery policy after restore.

## Related documents

| subject | document |
|---|---|
| provider request and response behavior | [Provider boundary](providers.md) |
| tool activation and execution | [Tool interface](tool-interface.md) |
| process, network, and sandbox authority | [Process and network boundary](sandbox.md) |
