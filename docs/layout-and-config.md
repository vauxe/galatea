# Layout and Configuration

## Agent Directory

`--agent` selects exactly one directory:

```text
agent/
  config.json
  seed.md
  skills/                         optional
    <skill-name>/
      SKILL.md
      scripts/                    optional
      references/                 optional
      assets/                     optional
  store/
    agent.sqlite
    agent.lock
    content/
    views/
      profile.md
      goals.md
      memory.md
    shell-sessions/               present when durable shell is used
```

`config.json` is required by `create` and `open`. `seed.md` is required by
`create` and becomes the initial profile. Runtime owns `store/`.

`agent.lock` gives one process ownership of the store. `agent.sqlite` contains
the seven application tables. `content/` contains digest-addressed objects.
`views/` contains generated readable projections of current state.
`shell-sessions/` contains the bounded state owned by durable command workers.

Galatea resolves the directory passed to `--agent`. Paths embedded in the
configuration must satisfy the rules of their individual fields.

## Commands and Threads

```sh
dotnet run --project src/Galatea.App -- create --agent <directory> [--cwd <absolute-directory>]
dotnet run --project src/Galatea.App -- open --agent <directory> [--cwd <absolute-directory>]
dotnet run --project src/Galatea.App -- open --agent <directory> --thread <thread-id> [--cwd <absolute-directory>]
dotnet run --project src/Galatea.App -- open --agent <directory> --new-thread [--cwd <absolute-directory>]
```

`create` creates the default thread. `open` selects that thread unless
`--thread` or `--new-thread` is present. `--cwd` sets the selected thread's
working directory. A new thread uses `--cwd` or the host's current directory.

Each thread has a typed context and an independent revision. `max_threads`
bounds main and scratch-subagent threads together.

## JSON Rules

`config.json` is strict UTF-8 JSON with a maximum size of 1 MiB and nesting
depth of 64. Field names are case-sensitive. Every object rejects duplicate and
unknown fields. Comments and trailing commas are rejected.

The top-level shape is:

```json
{
  "model": { "kind": "stub" },
  "tools": {
    "skills": true,
    "mcp": []
  },
  "peers": {},
  "limits": {}
}
```

`model` is required. `tools`, `peers`, and `limits` are optional.

## Model

The deterministic provider has one field:

```json
{
  "model": { "kind": "stub" }
}
```

OpenAI-compatible and Anthropic API-key providers use:

```json
{
  "model": {
    "kind": "openai-responses",
    "model": "model-name",
    "base_url": "https://api.openai.com/v1",
    "key_env": "OPENAI_API_KEY",
    "max_tokens": 4096,
    "reasoning_effort": "medium"
  }
}
```

`kind` may be `openai-chat`, `openai-responses`, or `anthropic`. `model` and
`key_env` are required. `base_url`, `max_tokens`, and `reasoning_effort` are
optional, except that Anthropic requires `max_tokens`.

`key_env` names an environment variable. The provider reads its value when the
agent opens. Default base URLs are:

| kind | default |
|---|---|
| `openai-chat` | `https://api.openai.com/v1` |
| `openai-responses` | `https://api.openai.com/v1` |
| `anthropic` | `https://api.anthropic.com` |

ChatGPT/Codex providers use:

```json
{
  "model": {
    "kind": "openai-chatgpt",
    "model": "model-name",
    "auth_file": "/absolute/path/to/auth.json",
    "reasoning_effort": "medium"
  }
}
```

`kind` may be `openai-chatgpt` or `openai-chatgpt-lite`. `model` is required.
`auth_file` and `reasoning_effort` are optional. The default authentication path
comes from the active Codex home. The authentication source refreshes access
tokens for the provider session.

Provider kind selects one wire protocol for the session.

## Agent Skills

`tools.skills` defaults to `true`. At activation, Galatea scans the optional
`skills/` directory and publishes `skill` when at least one package is valid.

Each immediate child directory is one package. Its directory name equals the
`name` in `SKILL.md` YAML frontmatter. Names use lowercase ASCII letters,
digits, and single hyphens. Package directories, `SKILL.md`, and resource path
segments are direct paths rather than links.

The `skill` tool can list packages, load the exact activated `SKILL.md`, and
load bounded files below `scripts/`, `references/`, or `assets/`. Instruction
digest checks keep one activation bound to one exact `SKILL.md`. Skill content
can guide a model but does not add tools or host authority.

Set `"skills": false` to omit the skill catalog.

## Local Files and Durable Shell

Local tools are enabled by `tools.local`:

```json
{
  "tools": {
    "local": {
      "root": "/absolute/workspace",
      "exclude": ["/absolute/workspace/private"],
      "files": true,
      "shell": {
        "program": "/bin/sh",
        "arguments": ["-c"]
      }
    }
  }
}
```

`root` is an existing absolute directory and is the path authority for
`open`, `search`, `apply_patch`, and shell working-directory selection. The
agent store is always excluded. `exclude` accepts at most 64 absolute paths.
Root, selected paths, and their traversed segments must satisfy the adapter's
link policy. `files` defaults to `true`.

`shell` publishes the Linux durable pipe adapter. `program` is an existing
absolute executable path. `arguments` contains at most 64 nonblank strings.
The configured root restricts the starting working directory; the launched
command uses the host process's filesystem, process, and network authority.
See [Shell](shell.md) and [Process and Network Boundary](sandbox.md).

## Scratch Subagents

Scratch subagents are enabled by `tools.subagents`:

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

`environment` is the child profile and instruction context.
`working_directory` is an existing absolute directory. `tools` contains unique
published tool names and defines the maximum child tool surface. A start call
selects a subset of that list. Child contexts also receive reply and
continuation capabilities.

`max_subagents` bounds concurrently running scratch runners. Each start can
choose smaller bounds up to 16 model turns, 4 actions per turn, and the
configured model-attempt duration. Child threads count toward `max_threads`,
and child work uses the common active-work limits.

See [Subagents and Peers](subagents.md).

## Persistent Peers

`peers` binds model-visible aliases to created agent directories:

```json
{
  "peers": {
    "reviewer": {
      "agent": "/absolute/agents/reviewer"
    }
  }
}
```

Aliases contain 1 through 64 ASCII letters, digits, underscores, or hyphens.
At sender activation, Galatea reads each peer's identity, default thread,
configuration digest, content limits, and work limits. One receiver identity
has one alias, and the sender cannot address itself.

The `message` tool accepts only an alias and bounded text. Delivery uses the
receiver's external event boundary and pending-event capacity. Restart recovery
reuses the sending operation identity.

## MCP Tools

Each `tools.mcp` entry mounts one MCP server. Prefixes are unique.

Stdio example:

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
          "arguments": ["--root", "/absolute/path/to/work"],
          "max_message_bytes": 1048576
        }
      }
    ]
  }
}
```

Streamable HTTP example:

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

Every timeout and byte limit is a positive integer. Stdio `arguments` contains
at most 64 nonblank strings. HTTP URLs are absolute `http` or `https` URLs.

Activation negotiates MCP revision `2025-11-25`, sends
`notifications/initialized`, and follows `tools/list` cursors. A server tool
named `name` is published as `<prefix>_name`. Published names match
`[a-zA-Z0-9_-]{1,64}`. Duplicate names, invalid schemas, and incomplete
discovery reject the complete mount.

`max_tools` bounds configured mounts and the final combined external tool
registry. Tool descriptions are bounded to 8 KiB and input schemas to 64 KiB.

## Limits

Every limit is a positive whole number. Omitted fields use these defaults:

| field | default | purpose |
|---|---:|---|
| `max_inline_bytes` | 65,536 | UTF-8 bytes in one inline text value |
| `max_referenced_bytes` | 67,108,864 | bytes in one referenced content object |
| `max_input_bytes` | 65,536 | UTF-8 bytes in one stdin line |
| `max_provider_response_bytes` | 8,388,608 | bytes read from one provider response |
| `max_model_envelope_bytes` | 16,777,216 | bytes in retained neutral model evidence |
| `model_attempt_ms` | 600,000 | Runtime wait deadline for one model attempt |
| `operation_attempt_ms` | 600,000 | Runtime wait deadline for one external operation or reconciliation attempt |
| `max_pending_events` | 128 | external events admitted before settlement |
| `max_active_operations` | 512 | non-model external and reminder operations before settlement |
| `max_reminders` | 64 | waiting reminder operations |
| `max_threads` | 64 | main and scratch thread rows in one agent store |
| `max_subagents` | 8 | concurrently running scratch runners |
| `max_tools` | 256 | combined published external tools |
| `max_cadence_steps` | 256 | loop steps in one host drain cycle |
| `max_context_bytes` | 8,388,608 | estimated bytes in one model context |
| `max_history_facts` | 256 | recent durable history facts considered for context |
| `retained_history_positions` | 100,000 | recent global-position window whose settled detail remains eligible for context and recall |
| `max_effects` | 64 | effects in one decision |
| `max_goals` | 64 | current goals |
| `max_memories` | 256 | current retained memories |

Example overrides:

```json
{
  "limits": {
    "max_pending_events": 64,
    "max_active_operations": 128,
    "max_reminders": 32,
    "max_context_bytes": 1048576,
    "retained_history_positions": 50000
  }
}
```

`max_input_bytes` is at most `max_inline_bytes`. `max_reminders` is at most
`max_active_operations`. `max_inline_bytes` also holds the built-in instruction
and decision format. Array-backed byte limits fit the runtime array limit.

Pending-event capacity governs new external admissions after exact deduplication.
Derived events keep the observation path for already committed operations.
Active-operation and reminder limits are checked before a decision commits.

Retention runs in bounded passes after recovery and before a clean close. It
clears eligible detail outside the retained window while preserving causal
metadata and protected evidence. See [State, History, and Context](memory.md).

## Store Backup API

`Galatea.Runtime.Backup.create` snapshots one open store to a new directory.
The artifact contains `manifest.json`, `agent.sqlite`, and `content/<digest>`.
`Backup.restore` validates that artifact and publishes a new store directory.
Both operations require an absent destination and reject overlapping source and
destination paths.

The artifact covers Runtime's SQLite state and catalogued content. Copy agent
configuration, seed material, and skills separately for a complete deployment
backup. Credential sources remain external. Quiesce or recreate live shell and
MCP processes; their process ownership and session state are outside the
artifact.

## Credential and Process Scope

Configuration contains environment-variable names and authentication-file
paths. Provider keys remain in the selected environment or authentication
source.

Local shell and stdio MCP entries start configured executables directly. HTTP
providers and MCP mounts connect to configured URLs. These adapters use the
host process's operating-system identity and network access. See
[Process and Network Boundary](sandbox.md) for deployment guidance.
