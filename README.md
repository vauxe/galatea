# Galatea

Galatea is a self-hosted runtime for agents that perform long, tool-assisted
tasks. It records accepted inputs, model decisions (`Decision`), and requested
external actions. Current state and the records that explain it survive model
calls and host restarts.

SQLite is the source of durable order. Model and tool calls run outside
database transactions. A provider response must be valid and based on state
that has not changed before it can update that state. An external action is
recorded before it runs. Providers, tools, clients, and transports remain
replaceable.

## Quick start

This path uses the deterministic local stub. It needs no provider credentials.

Install the .NET SDK pinned by `global.json`, then restore and build:

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build galatea.slnx --no-restore -v quiet -graphBuild -m:1
```

Create a temporary agent directory outside the repository. Keep the same shell
open because later commands reuse the variable.

On macOS or Linux:

```sh
agent_dir="$(mktemp -d)/galatea-agent"
mkdir -p "$agent_dir"
cp galatea.config.example.json "$agent_dir/config.json"
cp seed/seed.md "$agent_dir/seed.md"
dotnet run --project src/Galatea.App --no-build -- create --agent "$agent_dir"
```

On Windows PowerShell:

```powershell
$agentDir = Join-Path ([System.IO.Path]::GetTempPath()) ("galatea-agent-" + [guid]::NewGuid())
New-Item -ItemType Directory -Path $agentDir | Out-Null
Copy-Item galatea.config.example.json (Join-Path $agentDir config.json)
Copy-Item seed/seed.md (Join-Path $agentDir seed.md)
dotnet run --project src/Galatea.App --no-build -- create --agent $agentDir
```

After the command starts, enter a nonblank line. The stub returns the same text
as one JSONL object on stdout. For example:

```json
{"sequence":9,"text":"reply text"}
```

`sequence` is the reply's durable position, so its value can differ.

At an empty prompt, press Ctrl-D on macOS or Linux, or Ctrl-Z followed by Enter
in a Windows console, to close the process. Reopen the default thread with the
variable created above:

```sh
dotnet run --project src/Galatea.App --no-build -- open --agent "$agent_dir"
```

```powershell
dotnet run --project src/Galatea.App --no-build -- open --agent $agentDir
```

Use `serve` when scheduling must continue after stdin disconnects:

```sh
dotnet run --project src/Galatea.App --no-build -- serve --agent "$agent_dir"
```

```powershell
dotnet run --project src/Galatea.App --no-build -- serve --agent $agentDir
```

Startup reports and selected thread identities are written to stderr.
The example directory may be removed by the operating system. For lasting or
sensitive state, choose a protected directory outside the repository and back
it up under your deployment policy.

## Run modes

| command | purpose |
|---|---|
| `create` | create the store and default thread |
| `open` | process durable work and stdin, then close cleanly after EOF |
| `serve` | continue scheduling and recovery after EOF until cancellation |

Every command requires `--agent`. Thread selection, working-directory options,
and the complete configuration reference are defined in
[Layout and configuration](docs/layout-and-config.md).

## Configuration

`config.json` is strict UTF-8 JSON. Its top-level fields are:

| field | purpose |
|---|---|
| `model` | select one model provider |
| `sandbox` | bind a verified Docker Sandbox when shell is enabled |
| `plugins` | select local Agent Plugin directories |
| `tools` | enable Skills, local files, shell, subagents, and MCP |
| `peers` | name persistent peer agents |
| `limits` | bound content, context, incomplete work, and concurrency |

The committed example selects `{ "kind": "stub" }`. Provider configuration
stores credential locations or environment-variable names, never raw
credentials.

## Implemented capabilities

| area | current implementation |
|---|---|
| durable loop | sourced Events, logical Operations, physical Attempts, ordered commits, recovery, and explicit replay policy |
| agent state | shared profile, goals, and memories; thread-local context and history |
| context | deterministic selection, omission reporting, status, recall, and optional retention |
| tools | local file tools, Docker Sandbox shell, Skills, MCP, reminders, replies, subagents, and peer messages |
| providers | stub, OpenAI Chat Completions, OpenAI Responses, Anthropic Messages, and ChatGPT/Codex transports |
| storage | six generated SQLite tables, digest-addressed content, generated views, and validated backup and restore |

Ordinary tests use local implementations and fake providers. Real-provider
checks require separate authorization and credentials.

## Documentation

Choose a document by the question you need answered:

| question | document |
|---|---|
| Why is Galatea designed this way? | [Architecture](ARCHITECTURE.md) |
| How do I complete a common setup or operator task? | [Common operations](docs/operations.md) |
| How do I configure and run an agent? | [Layout and configuration](docs/layout-and-config.md) |
| How do state, history, context, recall, and retention differ? | [State, history, and context](docs/memory.md) |
| What does a model provider receive and return? | [Provider boundary](docs/providers.md) |
| How are tools published, validated, and executed? | [Tool interface](docs/tool-interface.md) |
| How does the durable shell behave? | [Durable shell](docs/shell.md) |
| How do scratch subagents and persistent peers differ? | [Subagents and peers](docs/subagents.md) |
| Which process and network permissions apply? | [Process and network boundary](docs/sandbox.md) |
| How are project-owned MCP servers built and mounted? | [Project MCP servers](mcp/README.md) |

Contributor workflow is in [AGENTS.md](AGENTS.md). Contribution requirements
are in [CONTRIBUTING.md](CONTRIBUTING.md). Security reporting and deployment
guidance are in [SECURITY.md](SECURITY.md).

## Repository layout

| path | responsibility |
|---|---|
| `src/Galatea.Core` | semantic types, context construction, Decision validation, and pure transitions |
| `src/Galatea.Runtime` | persistence, scheduling, attempts, recovery, capacity, history, retention, and backup |
| `src/Galatea.App` | configuration, providers, tools, packages, processes, networks, and user interfaces |
| `mcp/` | project-owned external MCP adapters |
| `seed/` | initial agent material |
| `docs/` | detailed subsystem documentation |
| `tests/` | Core, Runtime, and App test executables |

For build, test, formatting, and lint commands, use
[AGENTS.md](AGENTS.md#build-test-and-run).
