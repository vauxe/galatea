# Galatea agent guide

This file defines contributor and agent workflow. It is not a design
specification.

## Read before changing code

1. Read [README.md](README.md) for the product, current capabilities, and
   documentation map.
2. If a change affects semantics, persistence, scheduling, recovery, or a layer boundary, read [ARCHITECTURE.md](ARCHITECTURE.md).
   It describes the design. [Implementation status](docs/status.md) describes the code and its gaps.
3. Read only the subsystem document that owns the contract you will change.

| change area | owning document |
|---|---|
| CLI, directories, configuration, limits, budgets, backup | [Layout and configuration](docs/layout-and-config.md) |
| request composition, compaction, notes, history access, retention | [Context and memory](docs/memory.md) |
| model adapters, dialects, operating instruction | [Provider boundary](docs/providers.md) |
| Call lifecycle, authority, tools, checks, packages, MCP client | [Tool interface](docs/tool-interface.md) |
| Docker Sandbox shell | [Durable shell](docs/shell.md) |
| child Sessions and briefs | [Delegation](docs/subagents.md) |
| client wire messages and transports | [Client protocol](docs/client.md) |
| client state, effects, and rendering | [Client architecture](docs/client-architecture.md) |
| terminal interaction | [Terminal client](docs/terminal-client.md) |
| client regression tests and terminal acceptance | [Client testing and acceptance](docs/client-acceptance.md) |
| the gap between design and code | [Implementation status](docs/status.md) |
| task evaluation and strategy comparisons | [Evaluation](docs/evaluation.md) |
| process, network, and deployment authority | [Process and network boundary](docs/sandbox.md) |

## Code ownership

| path | responsibility |
|---|---|
| `src/Galatea.Runtime/Core` | semantic types, native item validation, pure rules, and model-context construction |
| `src/Galatea.Runtime` | persistence, admission, capacity, scheduling, invocation observations, recovery, history, retention, and backup |
| `src/Galatea.App` | configuration, providers, tools, packages, processes, networks, and backend client operations |
| `src/Galatea.App/Protocol` | client wire types, codecs, and bounded framing |
| `src/Galatea.App/Terminal` | terminal input, text editing, layout, cell grid, and frame output; no Runtime or conversation dependencies |
| `src/Galatea.App/Tui` | terminal rendering, interaction, and client-side state |
| `docs/` | detailed subsystem contracts |

Production assemblies are App and Runtime. Other source groups are modules within their owner.
Dependencies point inward:

```text
Galatea.App -> Galatea.Runtime
App.Tui -> App.Protocol
App.Tui -> App.Terminal
Runtime execution -> Runtime.Core
```

## Documentation rules

- Give each document one primary job.
  README explains how to start. Architecture explains design choices.
  Subsystem documents define exact contracts. Security defines trust and vulnerability reporting policy.
- Apply the writing rules in [ASD-STE100 Issue 9](https://www.asd-ste100.org/assets/files/ASD-STE100_ISSUE9.pdf).
  Limit procedural sentences to 20 words and descriptive sentences to 25 words.
  Give one instruction per sentence. Put a necessary condition before the instruction.
  Use active voice and complete sentences.
  Keep each paragraph on one topic, with no more than six sentences.
- Preserve technical detail when you divide long sentences.
- Use consistent technical nouns and verbs.
  Before claiming full STE compliance, check general words for their approved meaning and part of speech.
  Sentence-length checks alone do not establish compliance.
  Chinese translations use the same clarity principles, with natural Chinese grammar.
- State what happens before explaining why.
  Explain technical details where readers need them. Use sentence-case English headings.
- Define a project-specific term when it first appears.
  Keep real type and field names in code style. Explain their meaning in ordinary language.
  In Chinese translations, retain English terms when they are clearer than a literal translation.
  Distinguish hashes from text summaries.
- Put each fact in its owning document. Link to it instead of copying detailed
  configuration, limits, or lifecycle rules into several files.
- Architecture and the subsystem design documents define intended behavior.
  These include Context and memory, Provider boundary, Tool interface, Delegation, and Evaluation.
  Client protocol, Client architecture, Terminal client, and Client testing and acceptance also define intended behavior.
- Operational documents describe the running code.
  These include the README quick start, Layout and configuration, Common operations, Durable shell, Process and network boundary, and Security.
  Only `docs/status.md` records gaps between design and implementation.
  When code or design changes a gap, update that page in the same change.
- English documents are the committed source. Optional `*.zh-CN.md`
  translations stay local and are not required or checked by CI.
- Keep entry points and policy at the repository root. Put detailed subsystem
  material under `docs/` or beside the subsystem.
- `src/Galatea.App/Instructions.md` contains bundled runtime instructions,
  not contributor documentation.
- Do not invent retrospective ADRs. Record a new ADR only when an actual,
  expensive-to-reverse decision is made and after matching an established
  repository convention.

## Build, test, and run

```sh
dotnet run --project tools/Build -- --target check
dotnet run --project tools/Build -- --target unit
dotnet run --project tools/Build -- --target full
dotnet run --project src/Galatea.App
dotnet run --project src/Galatea.App -- serve
dotnet run --project src/Galatea.App -- open
```

Local development and CI use the FAKE build project in `tools/Build`.
Its dependencies use central package versions and a committed lock file.
Implicit restore runs in locked mode. Use `-- --list` to list targets.

`check` runs lint, one solution build, and the unit, integration, and e2e suites used by CI.
Shared target dependencies run once.
`unit` and `full` each restore locked packages and build before running their suites.
`full` covers integration and e2e. CI runs unit tests separately.

Tests for Unix behavior do not run on other platforms.
Optional tools under ignored `eval/` are outside the solution, build targets, and CI.

The build reads test projects from `galatea.slnx`.
The analyzer target runs on projects with the analyzer package reference.
Keep test projects in the solution's `tests/` folder.
This includes new projects in the checks.

Use `build` for locked restore and the solution graph build.
During an edit loop, build the owning project.
The build includes its referenced projects:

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

Every test must belong to a list whose name includes its test kind so CI
filters select it.
Core properties use FsCheck within the existing Expecto runner.
Bound case counts and generated input sizes.
Preserve shrinking and failure replay diagnostics.
Add properties for contracts, not implementation steps.
Keep specific interruption and recovery cases as example tests.

Shell tests use Unix commands and are skipped elsewhere. Shell resolution
remains platform-aware. Full App tests bind loopback fake servers. If a
restricted sandbox causes `TcpListener` to report `SocketException (13)`,
rerun those tests outside that sandbox.

## Formatting and CI

- `global.json` pins the .NET 10 SDK.
- `Directory.Build.props` treats compiler warnings as errors.
- Committed `packages.lock.json` files support locked restore.
- `dotnet run --project tools/Build -- --target lint` restores tools, checks formatting,
  restores locked packages, audits application and build dependencies, and
  runs analyzers.
- Fantomas is pinned in `.config/dotnet-tools.json`. Use
  `dotnet run --project tools/Build -- --target format` to format `src`, `tests`,
  and `tools`.
- G-Research F# analyzers run through the pinned `fsharp-analyzers` CLI.
  Production projects include analyzers-only package references with `GeneratePathProperty`.
  `Directory.Build.targets` uses the package path generated by NuGet.
  It never searches the cache or reads `project.assets.json`.
  After restoring tools and locked packages, run the analyzer alone with
  `dotnet msbuild galatea.slnx -t:AnalyzeFSharpProject -v:quiet -m:1`.
- CI promotes `GRA-STRING-001` and `GRA-STRING-002` to errors. Other analyzer
  findings remain warnings.

## Secrets and configuration

API keys come only from environment variables named by `key_env`.
`openai-chatgpt` and its legacy alias use Galatea-owned Sign in with ChatGPT registrations.
Never reuse or refresh Codex credentials for this provider.
See [Layout and configuration](docs/layout-and-config.md#model-providers).

Configuration and data locations follow [Layout and configuration](docs/layout-and-config.md).
Backend configuration comes only from the selected user application directory.
The selected workspace's `.galatea/config.json` supplies only documented defaults for new local Sessions.
Do not search parent directories for this file.
Do not use project files as provider or authority configuration.

Keep development caches and generated workspace copies under `artifacts/`, outside project `.galatea`.
`config.json` contains credential names or paths, never raw secrets.
Do not commit application data, authentication files, or a generated store.
