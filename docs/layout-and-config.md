# Layout and Configuration

One agent directory contains one persistent agent's host configuration, seed,
skills, and durable store. The host selects this directory explicitly. Galatea
does not search the working directory, parent directories, or a user-wide
configuration location.

## Agent Directory

```text
<agent-directory>/
  config.json
  seed.md
  skills/
  store/
```

- `config.json` is required on every run.
- `seed.md` is required only by `create`. Its exact content initializes the
  profile and is recorded in the store.
- `skills/` is optional Agent Skills content.
- `store/` is owned by Runtime. Do not edit it while Galatea is running.

All threads in one store share the profile, goals, and memory. Use separate
agent directories and explicit peer bindings when principals require
mechanical state separation.

## Create and Open

```sh
dotnet run --project src/Galatea.App -- create --agent <agent-directory> [--cwd <directory>]
dotnet run --project src/Galatea.App -- open --agent <agent-directory> [--thread <id> | --new-thread] [--cwd <directory>]
```

`create` requires no existing store and never falls back to open. It records
the seed, creates the stable default thread, and admits a startup event.
`open` requires the exact current store and never creates one. It does not read
`seed.md`.

Omitting both thread options opens the default thread. `--new-thread` creates a
thread and reports its identity on stderr. `--thread` opens that exact identity.
`--cwd` sets the selected thread's normalized default working directory; it
does not grant authority or select configuration.

Unknown, duplicate, positional, conflicting, or incomplete arguments reject
the whole invocation. These commands define the complete CLI.

Each non-blank stdin line is admitted as one sourced input. A committed console
reply becomes one stdout JSONL object with `sequence` and `text`. Output
delivery uses a stable action identity and the ordinary action-attempt,
authority, resource, timeout, uncertainty, and recovery contract.

## Configuration Rules

`config.json` is bounded strict UTF-8 JSON with one object root. Comments,
trailing commas, duplicate fields, unknown fields, and unknown enum values are
rejected. The complete top-level shape is:

```json
{
  "model": { "kind": "stub" },
  "tools": {},
  "limits": {},
  "peers": {}
}
```

Only `model` is required. Omitted optional fields use the fixed defaults below.
The file is loaded and resolved once per run. A later edit affects a later run,
never the active snapshot.

Configuration grants capability. Model output, tool output, file content,
messages, and skill instructions cannot add a capability. The host may reduce
configured reach through Runtime restrictions; a restriction cannot add reach.

## Model

The development stub accepts only its kind:

```json
{
  "model": {
    "kind": "stub"
  }
}
```

API-key providers use this shape:

```json
{
  "model": {
    "kind": "openai-chat",
    "account": "primary-openai-account",
    "model": "provider-model-id",
    "base_url": "https://api.openai.com/v1",
    "key_env": "OPENAI_API_KEY",
    "max_tokens": 8192,
    "reasoning_effort": "medium"
  }
}
```

`kind` is one of `openai-chat`, `openai-responses`, or `anthropic`.
`account`, `model`, and `key_env` are required. `base_url`, `max_tokens`, and
`reasoning_effort` are optional, except Anthropic requires `max_tokens`.
An omitted endpoint uses the provider default. `key_env` names an environment
variable and never contains the secret itself.

ChatGPT subscription access uses an existing Codex login:

```json
{
  "model": {
    "kind": "openai-chatgpt",
    "account": "primary-chatgpt-account",
    "model": "provider-model-id",
    "auth_file": "/absolute/path/to/auth.json",
    "reasoning_effort": "medium"
  }
}
```

The kind is `openai-chatgpt` or `openai-chatgpt-lite`. `account` and `model`
are required. `auth_file` and `reasoning_effort` are optional. An omitted auth
path uses the current Codex home. Galatea does not perform login.

Provider kind selects one exact wire protocol. Galatea does not infer a kind
from the model name, probe metadata at startup, retry a rejected request under
another protocol, or use provider session state as agent state.

`account` is the stable host-owned authority identity recorded for new model
attempts. A bearer may rotate only within that selected account. The provider,
model, endpoint, account, adapter, exact context, policy digest, and resource
reservation are recorded before provider I/O.

The selected Codex `auth.json` file has a single-writer contract while Galatea
runs. Credential refresh may prepare a later Runtime-owned model attempt but
never resends the rejected request. See [Provider Boundary](providers.md) for
the proposal, continuation, transport, and credential contracts.

## Tools

```json
{
  "tools": {
    "state": true,
    "skills": true,
    "local": null,
    "subagents": null,
    "mcp": []
  }
}
```

Do not write `null` for `local` or `subagents`; omit those fields when disabled.
`state` and `skills` default to `true`. `mcp` defaults to an empty array.

State tools publish `status`, `recall`, `remind`, and `cancel_reminder`.
Skills publish one bounded `skill` tool when a valid `skills/` directory has at
least one package. Profile, goal, and memory changes are model proposal state
changes, not tools.

### Local Files and Shell

```json
{
  "tools": {
    "local": {
      "root": "/absolute/workspace",
      "exclude": [
        "/absolute/workspace/private"
      ],
      "files": true,
      "shell": {
        "program": "/bin/sh",
        "arguments": ["-lc"]
      }
    }
  }
}
```

`root` is required and absolute. Every exclusion is absolute. `files` defaults
to true and publishes `open`, `search`, and `apply_patch`. An optional `shell`
requires an absolute interpreter program and up to 64 fixed arguments.

The selected agent directory is added to the exclusions automatically. These
checks are permissions, not operating-system confinement. The implemented
adapter is unconfined; see [Sandbox Boundary](sandbox.md).

### Scratch Subagents

```json
{
  "tools": {
    "subagents": {
      "environment": "review",
      "working_directory": "/absolute/workspace",
      "tools": ["open", "search"]
    }
  }
}
```

`environment`, absolute `working_directory`, and `tools` are required.
Tool names must be unique and must resolve to configured base registrations.
The child receives only its explicit scratch material and selected tools. It
does not receive the caller's profile, goals, memory, thread, or capabilities.

### MCP

A stdio mount is:

```json
{
  "tools": {
    "mcp": [
      {
        "prefix": "example",
        "authority": "example-mcp-authority",
        "credential": "example-mcp-principal",
        "discovery_timeout_ms": 30000,
        "call_timeout_ms": 600000,
        "transport": {
          "kind": "stdio",
          "command": "example-mcp-server",
          "arguments": [],
          "max_message_bytes": 16777216
        }
      }
    ]
  }
}
```

A Streamable HTTP transport replaces `transport` with:

```json
{
  "kind": "http",
  "url": "https://mcp.example.test/mcp",
  "max_response_bytes": 16777216
}
```

Each mount requires a valid tool-name `prefix`, stable `authority` and
`credential` identities, positive discovery and call deadlines, and exactly
one transport. Discovered tools publish as `<prefix>_<server-name>`.
Discovery is untrusted and atomic: an invalid or failed mount publishes
nothing. MCP supplies no call-linked recovery evidence, so calls are unsafe to
repeat and reconcile-only. Stdio is unconfined local execution. HTTP is a
remote trust boundary, not a local sandbox.

## Persistent Peers

```json
{
  "peers": {
    "reviewer": {
      "agent": "/absolute/path/to/reviewer-agent"
    }
  }
}
```

Each alias accepts only one absolute `agent` directory. The host opens the
receiver's existing store, rejects a self-binding, and binds the receiver
identity, receiver configuration digest, and admission limits into the
sender's `message` contract. The model selects only an alias, never a path.
The stores, profiles, goals, memory, tools, and credentials remain separate.

## Limits

All limit fields are optional positive whole numbers:

| field | default |
|---|---:|
| `max_inline_bytes` | 65,536 |
| `max_referenced_bytes` | 67,108,864 |
| `max_input_bytes` | 65,536 |
| `max_provider_response_bytes` | 8,388,608 |
| `max_model_envelope_bytes` | 16,777,216 |
| `model_attempt_ms` | 600,000 |
| `action_attempt_ms` | 600,000 |
| `total_capacity_units` | 1,000,000,000 |
| `recovery_reserve_units` | 10,000,000 |
| `max_pending_events` | 128 |
| `max_threads` | 64 |
| `max_tools` | 256 |
| `max_cadence_steps` | 256 |
| `max_reminders` | 64 |
| `max_subagents` | 8 |
| `max_context_units` | 8,000,000 |
| `available_context_units` | 6,000,000 |
| `response_reserve_units` | 1,000,000 |
| `context_recovery_reserve_units` | 1,000,000 |

`max_input_bytes` cannot exceed `max_inline_bytes`. Inline content, provider
responses, and the model envelope must each fit the runtime array limit. The
recovery reserve must be smaller than total capacity. Available context plus
both context reserves cannot exceed maximum context, including at numeric
boundaries. MCP mount count and the complete activated registry must fit
`max_tools`. Other derived limits are validated together before the store is
opened for work.

`max_threads` limits admitted and in-progress thread streams, not durable
thread identities. A dormant thread remains resumable. A due reminder waits
and retries when every active slot is occupied.

The runtime reserves capacity for an honest minimum next context, response,
failure, uncertainty, and recovery. Exhaustion leaves affected work visible;
it never erases state or proves completion.

## Configuration Changes and Recovery

A later run may select a different provider or tool for new work. Any
undispatched, uncertain, or possibly running call still requires its recorded
adapter and authority binding for recovery. Do not remove that recovery path
until the call settles. If the path is unavailable, Galatea reports the block
instead of substituting another implementation.

Changing `config.json` affects later work while stored state and existing
authority facts remain unchanged. Opening validates the exact SQLite tables,
indexes, constraints, integrity, and foreign keys and accepts the matching
structure.
