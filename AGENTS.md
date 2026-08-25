# Galatea Agent Guide

This file defines contributor and agent workflow. It is not a design spec.

For ordinary implementation and review work, read:

1. [README.md](README.md) — overview, implementation status, and documentation map.
2. [ARCHITECTURE.md](ARCHITECTURE.md) — rationale, state model, and transition contract.

Then read only the relevant subsystem notes under `docs/`.

## Current Code Map

| path | responsibility |
|---|---|
| `src/Galatea.Core` | Pure semantic types, Decision validation, record transitions, and model-context construction. |
| `src/Galatea.Runtime` | Single-writer loop, admission, capacity, store, attempts, persistence, recovery, and serialization. |
| `src/Galatea.App` | Agent-directory configuration, input, provider, tool, output, MCP, subagent, peer, and process adapters. |
| `mcp/` | Project-owned external MCP adapters; outside `src/Galatea.Runtime` and `src/Galatea.Core`. |
| `seed/` | Agent seed material; not developer documentation. |
| `docs/` | Detailed subsystem notes; not first-read entry points. |

## Documentation

- Use plain, direct English in authoritative developer docs and code comments.
  Prefer short sentences and common words. State the rule before its reason.
- `seed/seed.md` may use first-person agent text because it is seed
  material. It is not an implicit process default.
- Keep entry points and policy at the repository root. Put secondary design
  notes under `docs/` and subsystem docs beside their subsystem.

## Build, Test, Run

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
build only the owning project; stale project references remain included:

```sh
dotnet build src/Galatea.App/Galatea.App.fsproj --no-restore -v quiet -m:1
dotnet build tests/Galatea.App.Tests/Galatea.App.Tests.fsproj --no-restore -v quiet -m:1
```

| test kind | scope |
|---|---|
| `unit` | Fast and CI-suitable. App tests may use temporary files, environment variables, and local process state. |
| `integration` | Real filesystem, process, or local HTTP behavior. |
| `e2e` | Fully wired Runtime with a scripted or fake model adapter. |
| `live` | Reserved for separately authorized real-provider checks; none are in the ordinary suite. |

Shell tests use Unix commands and are skipped elsewhere;
shell resolution remains platform-aware. Full App tests bind loopback fake
servers. If restricted sandboxing causes `TcpListener` to report
`SocketException (13)`, rerun those tests outside that sandbox.

## Tooling And CI

- `global.json` pins the .NET 10 SDK. `Directory.Build.props` treats compiler
  warnings as errors.
- Committed `packages.lock.json` files make restore reproducible. CI uses locked
  restore and audits with
  `dotnet list galatea.slnx package --vulnerable --include-transitive --no-restore`.
- Fantomas is pinned in `.config/dotnet-tools.json` and configured by
  `.editorconfig`. Run `dotnet tool restore` once, then format with
  `dotnet fantomas src tests mcp` or verify with
  `dotnet fantomas --check src tests mcp`.
- G-Research F# analyzers run separately through the pinned
  `fsharp-analyzers` CLI; they are not compiler checks. Production projects
  carry analyzers-only `PackageReference` entries. Point `--analyzers-path` to
  `~/.nuget/packages/g-research.fsharp.analyzers/*/analyzers/dotnet/fs`.
  CI's `lint` job promotes the culture-sensitive `String.StartsWith` and
  `EndsWith` checks (`GRA-STRING-001` and `GRA-STRING-002`) with
  `--treat-as-error`; other findings remain warnings. The same job checks
  Fantomas.

## Secrets And Configuration

Provider API keys come only from environment variables named by `key_env`.
`openai-chatgpt` and `openai-chatgpt-lite` use the non-key authentication path;
see the [Quick Start](README.md#quick-start) and
[configuration example](galatea.config.example.json).

Galatea never discovers configuration implicitly. `--agent` selects one
directory whose `config.json` contains credential names, never raw secrets.
