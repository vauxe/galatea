# Galatea

Galatea is a persistent agent runtime. It keeps current state and a causal
record of events, operations, attempts, and observations in one agent store.
The store owner schedules typed decisions and their external effects. Model and
tool waits may overlap; SQLite transactions order their durable commits.

The target design contract is [ARCHITECTURE.md](ARCHITECTURE.md). This README
reports the current checkout.

## Quick Start

Install the .NET SDK pinned by `global.json`, then create an agent directory:

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build galatea.slnx --no-restore -v quiet -graphBuild -m:1
mkdir -p ./agent
cp galatea.config.example.json ./agent/config.json
cp seed/seed.md ./agent/seed.md
dotnet run --project src/Galatea.App --no-build -- create --agent ./agent
```

The example uses the deterministic stub. It echoes each nonblank input line and
needs no credential.

Reopen the default thread:

```sh
dotnet run --project src/Galatea.App --no-build -- open --agent ./agent
```

Select or create a thread explicitly:

```sh
dotnet run --project src/Galatea.App --no-build -- open --agent ./agent --thread <thread-id>
dotnet run --project src/Galatea.App --no-build -- open --agent ./agent --new-thread --cwd /absolute/work
```

`--agent` selects one directory. `create` reads `config.json` and `seed.md` and
creates `store/`. `open` reads the configuration and existing store. `--cwd`
sets the selected thread's working directory.

Each nonblank stdin line becomes an input event. A console reply is one stdout
JSONL object:

```json
{"sequence":12,"text":"reply text"}
```

Diagnostics and the selected thread identity go to stderr. EOF performs one
final drain and retention pass. Ready work remains durable for the next `open`.

## Configuration

`config.json` is strict UTF-8 JSON with four top-level sections:

- `model` selects the provider;
- `tools` enables skills, local files, durable shell, scratch subagents, and
  MCP mounts;
- `peers` binds persistent-agent aliases to agent directories;
- `limits` overrides bounded defaults for content, attempts, unfinished work,
  context, state, and retention.

Supported model kinds are `stub`, `openai-chat`, `openai-responses`,
`anthropic`, `openai-chatgpt`, and `openai-chatgpt-lite`.

API-key providers read the environment variable named by `key_env`. ChatGPT
providers read a Codex authentication file. Configuration stores credential
locations rather than credential values.

See [Layout and Configuration](docs/layout-and-config.md) for the complete
schema and examples.

## Implemented Design

- Pure Core types and validation for decisions, state transitions, reminders,
  tool contracts, and bounded contexts.
- A fair Runtime scheduler with serialized commits, atomic decisions, logical
  work capacity, hard attempt deadlines, and restart reconciliation.
- One generated and validated seven-table SQLite schema.
- Digest-addressed content, bounded retention, readable generated state views,
  and validated store backup and restore APIs.
- Profile, goal, memory, reminder, continuation, reply, status, recall, and
  external-tool effects.
- Agent skills and bounded local `open`, `search`, and preconditioned `apply_patch`
  tools.
- Durable Linux pipe sessions with `run`, `interact`, `terminate`, and recovery.
- Scratch subagents represented as ordinary child threads and operations.
- Idempotent messaging between configured persistent agent stores.
- MCP discovery and execution over stdio and Streamable HTTP.
- OpenAI Chat Completions, OpenAI Responses, Anthropic Messages, and standard
  and Lite ChatGPT/Codex transports.
- Deterministic stub, fake-provider, recovery, integration, and end-to-end
  tests.

Ordinary tests use local and fake providers. Real-provider checks require
separate authorization and credentials.

## Design Alignment

The current checkout materializes attempt results and reminder notifications in
`observations`, giving seven application tables. It schedules ready work with
durable frozen sweeps, uses separate model and effect result unions, and runs
bounded retention passes after recovery and clean close.

The target contract records each terminal result on its attempt, keeps events
immutable and derives their progress from model operations, represents
asynchronous notifications as events, schedules retries by `ready_at`, uses one
call-outcome algebra, derives completion capacity from unfinished operations,
and makes semantic compaction explicit. Those changes are design
work until their Runtime, target-schema, and conformance tests are implemented.
Subsystem notes continue to describe the current behavior.

## Repository Map

| path | responsibility |
|---|---|
| `src/Galatea.Core` | pure semantic types, decisions, transitions, pending-work rules, and context selection |
| `src/Galatea.Runtime` | loop, serialized commits, store, history, content, scheduling, recovery, retention, views, and backup |
| `src/Galatea.App` | CLI, configuration, providers, built-in tools, output, MCP, subagents, peers, and process adapters |
| `mcp/` | project-owned external MCP adapters |
| `seed/` | seed material used when an agent is created |
| `tests/` | Core, Runtime, and App test executables |

## Documentation

| question | document |
|---|---|
| Why is the agent loop structured this way? | [Architecture](ARCHITECTURE.md) |
| How do directories, configuration, credentials, and limits work? | [Layout and Configuration](docs/layout-and-config.md) |
| How are state, history, memory, recall, and retention handled? | [State, History, and Context](docs/memory.md) |
| How are provider messages converted to decisions? | [Provider Boundary](docs/providers.md) |
| How are built-in and MCP tools published and executed? | [Tool Interface](docs/tool-interface.md) |
| How do durable command sessions work? | [Shell](docs/shell.md) |
| How do scratch subagents and persistent peers work? | [Subagents and Peers](docs/subagents.md) |
| What authority applies to configured adapters? | [Process and Network Boundary](docs/sandbox.md) |

Contributor workflow lives in [AGENTS.md](AGENTS.md). Security reporting and
the runtime trust model live in [SECURITY.md](SECURITY.md).
