# Galatea

Galatea is a persistent agent runtime for long, tool-assisted work. It keeps
semantic state and causal history across model calls and host restarts. Model
and capability waits may overlap; short SQLite transactions order every
durable change.

Start here for the current product and implementation. Then read
[ARCHITECTURE.md](ARCHITECTURE.md) for the design and invariants, followed by
only the subsystem notes relevant to your change.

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

Run the scheduler until it receives a shutdown signal:

```sh
dotnet run --project src/Galatea.App --no-build -- serve --agent ./agent
```

Select or create a thread explicitly:

```sh
dotnet run --project src/Galatea.App --no-build -- open --agent ./agent --thread <thread-id>
dotnet run --project src/Galatea.App --no-build -- open --agent ./agent --new-thread --cwd /absolute/work
```

`--agent` selects one directory. `create` reads `config.json` and `seed.md` and
creates `store/`. `open` and `serve` read the configuration and existing store.
`--cwd` sets the selected thread's working directory.

Each nonblank stdin line becomes an input Event. A console reply is one stdout
JSONL object:

```json
{"sequence":12,"text":"reply text"}
```

Startup reports and the selected thread identity go to stderr. In `open`, EOF
performs a final drain and retention pass. In `serve`, EOF disconnects console
input while scheduling and recovery continue until cancellation.

## Configuration

`config.json` is strict UTF-8 JSON. Its top-level fields are:

- `model`: the model provider;
- `sandbox`: one verified Docker Sandbox binding;
- `plugins`: selected Agent Plugins packages;
- `tools`: Skills, local files, Docker Sandbox shell, scratch subagents, and
  MCP mounts;
- `peers`: persistent-agent aliases;
- `limits`: value, context, storage, and concurrency bounds.

Supported model kinds are `stub`, `openai-chat`, `openai-responses`,
`anthropic`, `openai-chatgpt`, and `openai-chatgpt-lite`.

API-key providers read the environment variable named by `key_env`. ChatGPT
providers read a Codex authentication file. Configuration stores credential
locations rather than credential values.

See [Layout and Configuration](docs/layout-and-config.md) for the exact schema
and examples.

## Implemented Design

- Pure Core types for bounded content, decisions, state changes, capability
  calls, reminders, context selection, and transition validation.
- One Runtime lifecycle for model and capability Operations, with terminal
  Attempts, per-attempt deadlines, concurrent external waits, conditional late
  completion, recovery, exclusion keys, and `ready_at` scheduling.
- Six generated and validated SQLite tables: `state`, `threads`, `events`,
  `operations`, `attempts`, and `content_objects`.
- Atomic Decision application: state changes, capability Operations, and an
  optional continuation commit together.
- Digest-addressed content, explicit content resolution, optional history byte
  retention, generated state views, and validated backup and restore.
- Profile, goal, memory, reminder, continuation, reply, status, and recall
  behavior on the common contracts.
- Agent Skills from the agent directory and selected Agent Plugins 1.0
  packages. Package and skill activation problems are reported at startup.
- Bounded local `open`, `search`, and preconditioned `apply_patch` tools.
- Durable Linux pipe sessions whose model-selected commands run through one
  verified Docker Sandbox.
- Scratch subagents as child threads and ordinary Operations, plus idempotent
  messages between configured persistent agent stores.
- MCP discovery and calls over stdio and Streamable HTTP.
- OpenAI Chat Completions, OpenAI Responses, Anthropic Messages, and standard
  and Lite ChatGPT/Codex transports.
- Deterministic, fake-provider, recovery, integration, and end-to-end tests.

Ordinary tests use local and fake providers. Live-provider checks use separate
authorization and credentials.

## Extension Model

The bundled client is the CLI. Other clients and input or output adapters fit
four existing boundaries without adding feature-specific Runtime state:

| direction | contract | examples |
|---|---|---|
| environment to agent | sourced, bounded, deduplicated Event admission | console input, ASR, webhooks, external schedules |
| agent to environment | `CapabilityAdapter` | tools, replies, TTS, notifications, devices, peers |
| client to and from agent | admission plus bounded projections | CLI; possible TUI, web, desktop, and voice clients |
| agent to model | `ModelAdapter` | hosted APIs and local model services |

`AgentActivation` validates one agent directory, resolves limits, validates
selected packages, and verifies the Docker Sandbox before the store opens.
Runtime then recovers interrupted model work, App freezes one capability
registry, and Runtime recovers capability work by stored fingerprint. New
adapters reuse Events, Operations, Attempts, and content objects; a new Core
semantic transition is the reason to change Core or Runtime.

## Repository Map

| path | responsibility |
|---|---|
| `src/Galatea.Core` | pure semantic types, decisions, transitions, and context selection |
| `src/Galatea.Runtime` | admission, capacity, ordered persistence, scheduling, attempts, recovery, history, retention, views, and backup |
| `src/Galatea.App` | host activation, CLI, providers, built-in tools, packages, Docker Sandbox, MCP, subagents, and peers |
| `mcp/` | project-owned external MCP adapters |
| `seed/` | seed material used when an agent is created |
| `tests/` | Core, Runtime, and App test executables |

## Documentation

| question | document |
|---|---|
| Why is the agent loop structured this way? | [Architecture](ARCHITECTURE.md) |
| How do directories, configuration, packages, and limits work? | [Layout and Configuration](docs/layout-and-config.md) |
| How are state, history, memory, recall, and retention handled? | [State, History, and Context](docs/memory.md) |
| How are provider messages converted to decisions? | [Provider Boundary](docs/providers.md) |
| How are built-in and MCP tools published and executed? | [Tool Interface](docs/tool-interface.md) |
| How are project-owned MCP servers built and mounted? | [Project MCP Servers](mcp/README.md) |
| How do durable command sessions work? | [Shell](docs/shell.md) |
| How do scratch subagents and persistent peers work? | [Subagents and Peers](docs/subagents.md) |
| What authority applies to configured adapters? | [Process and Network Boundary](docs/sandbox.md) |

Contributor workflow lives in [AGENTS.md](AGENTS.md). Security reporting and
the runtime trust model live in [SECURITY.md](SECURITY.md).
