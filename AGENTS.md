# Galatea agent guide

This file defines contributor and agent workflow. It is not a design
specification.

## Read before changing code

1. Read [README.md](README.md) for the product, current capabilities, and
   documentation map.
2. Read [ARCHITECTURE.md](ARCHITECTURE.md) when a change affects semantics,
   persistence, scheduling, recovery, or a layer boundary.
3. Read only the subsystem document that owns the contract you will change.

| change area | owning document |
|---|---|
| CLI, directories, configuration, limits, backup | [Layout and configuration](docs/layout-and-config.md) |
| state, history, context, recall, retention | [State, history, and context](docs/memory.md) |
| model adapters and Decision decoding | [Provider boundary](docs/providers.md) |
| tools, Skills, local files, MCP client | [Tool interface](docs/tool-interface.md) |
| Docker Sandbox shell | [Durable shell](docs/shell.md) |
| scratch subagents and persistent peers | [Subagents and peers](docs/subagents.md) |
| process, network, and deployment authority | [Process and network boundary](docs/sandbox.md) |
| project-owned MCP servers | [Project MCP servers](mcp/README.md) |

## Code ownership

| path | responsibility |
|---|---|
| `src/Galatea.Core` | semantic types, Decision validation, pure transitions, and model-context construction |
| `src/Galatea.Runtime` | persistence, admission, capacity, scheduling, Attempts, recovery, history, retention, and backup |
| `src/Galatea.App` | configuration, providers, tools, packages, processes, networks, peers, and user interfaces |
| `mcp/` | project-owned external MCP adapters; outside Core and Runtime |
| `seed/` | agent seed material; not developer documentation |
| `docs/` | detailed subsystem contracts |

Dependencies point inward:

```text
Galatea.App -> Galatea.Runtime -> Galatea.Core
Galatea.App ------------------> Galatea.Core
```

## Documentation rules

- Give each document one primary job. README onboards, Architecture explains
  why, subsystem documents define exact contracts, and Security defines trust
  and reporting policy.
- State the rule before its reason. Use short sentences, active voice, common
  words, and sentence-case English headings.
- Define a project-specific term when it first appears. Keep real type and
  field names in code style, then explain them in ordinary language.
- Put each fact in its owning document. Link to it instead of copying detailed
  configuration, limits, or lifecycle rules into several files.
- Describe the current implementation as current. Label proposals and future
  extensions explicitly.
- English documents are the committed source. Optional `*.zh-CN.md`
  translations stay local and are not required or checked by CI.
- Keep entry points and policy at the repository root. Put detailed subsystem
  material under `docs/` or beside the subsystem.
- `seed/seed.md` may use first-person agent text. It is runtime seed material,
  not a contributor instruction.
- Do not invent retrospective ADRs. Record a new ADR only when an actual,
  expensive-to-reverse decision is made and after matching an established
  repository convention.

## Build, test, and run

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build galatea.slnx --no-restore -v quiet -graphBuild -m:1
dotnet run --project tests/Galatea.Core.Tests --no-build
dotnet run --project tests/Galatea.Runtime.Tests --no-build
dotnet run --project tests/Galatea.App.Tests --no-build
dotnet run --project tests/Galatea.Core.Tests --no-build -- --filter-test-list unit
dotnet run --project tests/Galatea.Runtime.Tests --no-build -- --filter-test-list unit
dotnet run --project tests/Galatea.App.Tests --no-build -- --filter-test-list unit
dotnet run --project src/Galatea.App -- create --agent <agent-directory>
dotnet run --project src/Galatea.App -- open --agent <agent-directory>
dotnet run --project src/Galatea.App -- serve --agent <agent-directory>
dotnet run --project src/Galatea.App -- open --agent <agent-directory> --new-thread
```

Use the solution graph build as the repository-wide gate. During an edit loop,
build the owning project; its referenced projects are still included:

```sh
dotnet build src/Galatea.App/Galatea.App.fsproj --no-restore -v quiet -m:1
dotnet build tests/Galatea.App.Tests/Galatea.App.Tests.fsproj --no-restore -v quiet -m:1
```

| test kind | scope |
|---|---|
| `unit` | fast and CI-suitable; App tests may use temporary files, environment variables, and local process state |
| `integration` | real filesystem, process, or local HTTP behavior |
| `e2e` | fully wired Runtime with a scripted or fake model adapter |
| `live` | separately authorized real-provider checks; none belong to the ordinary suite |

Shell tests use Unix commands and are skipped elsewhere. Shell resolution
remains platform-aware. Full App tests bind loopback fake servers. If a
restricted sandbox causes `TcpListener` to report `SocketException (13)`,
rerun those tests outside that sandbox.

## Formatting and CI

- `global.json` pins the .NET 10 SDK.
- `Directory.Build.props` treats compiler warnings as errors.
- Committed `packages.lock.json` files support locked restore.
- CI audits packages with
  `dotnet list galatea.slnx package --vulnerable --include-transitive --no-restore`.
- Fantomas is pinned in `.config/dotnet-tools.json`. Run `dotnet tool restore`
  once, then use `dotnet fantomas src tests mcp` or
  `dotnet fantomas --check src tests mcp`.
- G-Research F# analyzers run through the pinned `fsharp-analyzers` CLI.
  Production projects include analyzers-only package references. Point
  `--analyzers-path` to
  `~/.nuget/packages/g-research.fsharp.analyzers/<version>/analyzers/dotnet/fs`.
- CI promotes `GRA-STRING-001` and `GRA-STRING-002` to errors. Other analyzer
  findings remain warnings.

## Secrets and configuration

API keys come only from environment variables named by `key_env`.
`openai-chatgpt` and `openai-chatgpt-lite` use the selected Codex `auth.json`.
See [Layout and configuration](docs/layout-and-config.md#model-providers).

Galatea does not discover configuration implicitly. `--agent` selects one
directory whose `config.json` contains credential names or paths, never raw
secrets. Do not commit a real agent directory, authentication file, or generated
store.
