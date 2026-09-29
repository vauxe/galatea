# Galatea agent guide

This file defines contributor and agent workflow. It is not a design
specification.

## Read before changing code

1. Read [README.md](README.md) for the product, current capabilities, and
   documentation map.
2. Read [ARCHITECTURE.md](ARCHITECTURE.md) when a change affects semantics,
   persistence, scheduling, recovery, or a layer boundary. It describes the
   design; [docs/status.md](docs/status.md) says what the code implements.
3. Read only the subsystem document that owns the contract you will change.

| change area | owning document |
|---|---|
| CLI, directories, configuration, limits, budgets, backup | [Layout and configuration](docs/layout-and-config.md) |
| request composition, compaction, notes, recall, retention | [Context and memory](docs/memory.md) |
| model adapters, dialects, operating instruction | [Provider boundary](docs/providers.md) |
| Call lifecycle, authority, tools, checks, packages, MCP client | [Tool interface](docs/tool-interface.md) |
| Docker Sandbox shell | [Durable shell](docs/shell.md) |
| child Sessions and briefs | [Delegation](docs/subagents.md) |
| client protocol, terminal client | [Client protocol and terminal client](docs/client.md) |
| the gap between design and code | [Implementation status](docs/status.md) |
| task evaluation and strategy comparisons | [Evaluation](docs/evaluation.md) |
| process, network, and deployment authority | [Process and network boundary](docs/sandbox.md) |

## Code ownership

| path | responsibility |
|---|---|
| `src/Galatea.Core` | semantic types, native item validation, pure rules, and model-context construction |
| `src/Galatea.Runtime` | persistence, admission, capacity, scheduling, Attempts, recovery, history, retention, and backup |
| `src/Galatea.App` | configuration, providers, tools, packages, processes, networks, and backend client operations |
| `src/Galatea.Protocol` | client wire types, codecs, and bounded framing |
| `src/Galatea.Terminal` | terminal input, text editing, layout, cell grid, and frame output; no Galatea dependencies |
| `src/Galatea.Tui` | terminal rendering, interaction, and client-side state |
| `seed/` | agent seed material; not developer documentation |
| `docs/` | detailed subsystem contracts |

Dependencies point inward:

```text
Galatea.App -> Galatea.Runtime -> Galatea.Core
Galatea.App ------------------> Galatea.Core
Galatea.App -> Galatea.Protocol <- Galatea.Tui -> Galatea.Terminal
```

## Documentation rules

- Give each document one primary job. README onboards, Architecture explains
  why, subsystem documents define exact contracts, and Security defines trust
  and reporting policy.
- State what happens before explaining why. Use complete sentences, active
  voice, and familiar words. Explain technical details where readers need them;
  avoid compressed lists of jargon. Use sentence-case English headings.
- Define a project-specific term when it first appears. Keep real type and
  field names in code style, then explain them in ordinary language. In Chinese
  translations, retain English terms when they are clearer than a literal
  translation; distinguish hashes from text summaries.
- Put each fact in its owning document. Link to it instead of copying detailed
  configuration, limits, or lifecycle rules into several files.
- Design documents describe the design: Architecture, Context and memory,
  Provider boundary, Tool interface, Delegation, Client protocol and terminal
  client, and Evaluation. Operational documents describe the running code:
  the README quick start, Layout and configuration, Common operations,
  Durable shell, Process and network boundary, and Security. `docs/status.md`
  is the only document that records the gap; update it in the same change
  that moves the code or the design.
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
dotnet run --project tests/Galatea.Terminal.Tests --no-build
dotnet run --project tests/Galatea.Core.Tests --no-build -- --filter-test-list unit
dotnet run --project tests/Galatea.Runtime.Tests --no-build -- --filter-test-list unit
dotnet run --project tests/Galatea.App.Tests --no-build -- --filter-test-list unit
dotnet run --project tests/Galatea.Terminal.Tests --no-build -- --filter-test-list unit
dotnet fsi --warnaserror+ eval/tests.fsx
dotnet run --project src/Galatea.App
dotnet run --project src/Galatea.App -- serve
dotnet run --project src/Galatea.App -- open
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
  once, then use `dotnet fantomas src tests eval` or
  `dotnet fantomas --check src tests eval`.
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

Configuration and data locations follow [Layout and configuration](docs/layout-and-config.md).
Do not discover runtime configuration from workspace files or parent directories.
`config.json` contains credential names or paths, never raw secrets. Do not
commit application data, authentication files, or a generated store.
