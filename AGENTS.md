# Galatea agent guide

This file defines development workflow. [CONTRIBUTING.md](CONTRIBUTING.md) defines proposal, pull request, and commit requirements.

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
| Docker Sandbox shell | [Shell](docs/shell.md) |
| child Sessions and briefs | [Delegation](docs/subagents.md) |
| client wire messages and transports | [Client protocol](docs/client.md) |
| client state, effects, and rendering | [Client architecture](src/Galatea.App/Tui/README.md) |
| terminal interaction | [Terminal client](docs/terminal-client.md) |
| avatar assets, rendering, lifecycle, and native builds | [Terminal avatar](docs/avatar.md) |
| test organization, runner, and process fixtures | [Testing](docs/testing.md) |
| client regression tests and terminal acceptance | [Client testing and acceptance](docs/client-acceptance.md) |
| the gap between design and code | [Implementation status](docs/status.md) |
| task evaluation and strategy comparisons | [Evaluation](docs/evaluation.md) |
| process, network, and deployment authority | [Process and network boundary](docs/sandbox.md) |

[Architecture](ARCHITECTURE.md#responsibilities-and-dependencies) owns module boundaries.
The [source maps](README.md#documentation) identify implementation files.

## Implementation rules

- Parse external input once; pass typed values inside the boundary.
- Return `Result` for expected refusals. Use exceptions for bugs and failed I/O.
- Give each mutable state and resource one owner. Bound queues and I/O.
- Keep decisions pure and transaction reads and writes together.
- Use modules for logic and concrete owner types for resource lifetimes.
- Keep each contract in one place. Add public APIs and configuration only for a concrete consumer.

## Complete multi-step changes

Keep the agreed deliverables and acceptance criteria under stable identifiers.
For the current refactor, use the [acceptance inventory](docs/status.md#refactor-acceptance).
Read the complete inventory when starting or resuming work. A conversation summary or a successful build does not replace it.

Track implementation and acceptance separately. Record the implementation location, reviewed code revision,
and relevant structural, automated, and manual evidence before closing an item.
Keep partial, unreviewed, and untested requirements open. Existing commits do not establish completeness.
Update the inventory with each affected change; retain the original criteria when recording progress.

Record a proposed scope change against its original requirement, with its reason and consequences.
Do not silently drop a deliverable or count a deferred item as complete.
Routine implementation choices remain within the existing authorization.

Before reporting overall completion, compare every original requirement with the final code revision,
review the complete diff for regressions, and run the required checks for that revision.
Report any missing acceptance explicitly; describe partial completion at its actual scope.

## Documentation rules

- Give each document one primary job.
  README owns first launch and navigation; AGENTS owns development workflow; CONTRIBUTING owns contribution procedure; SECURITY owns security policy.
  Architecture explains design choices. Subsystem documents own exact contracts and procedures.
- Write plain, direct English with active voice and one topic per paragraph.
  Prefer short sentences; use a longer one to explain a cause or trade-off clearly.
  Use sentence-case English headings.
- Define project terms on first use. Keep real type and field names in code style;
  explain them in ordinary language and distinguish digests from summaries.
- State behavior before explaining details or reasons. Use established terms consistently,
  including in translations; retain English technical terms when clearer.
- Give each contract one owning document and link to it. Check root summaries and links when it changes.
  Architecture and subsystem design documents define intended behavior.
  README launch instructions, configuration, operations, shell, sandbox, avatar, and security describe running code.
  Only `docs/status.md` records implementation or acceptance gaps; update it when those gaps change.
- English documents are the committed source. Optional `*.zh-CN.md`
  translations stay local and are not required or checked by CI.
- Keep entry points and policy at the repository root. Put detailed subsystem
  material under `docs/` or beside the subsystem.
- `src/Galatea.App/Instructions.md` contains bundled runtime instructions,
  not contributor documentation.
- Do not invent retrospective ADRs. Record a new ADR only when an actual,
  expensive-to-reverse decision is made and after matching an established
  repository convention.

## Store compatibility

A compatibility baseline is a stored format whose data must remain usable, including internal-use data.
Before changing persisted data, identify the compatibility baseline.
Increment `Schema.formatVersion` when SQL, stored records, or codecs become incompatible with that baseline.
Keep the version unchanged for compatible changes.

Within one unpublished change, use one new version while no intermediate format requires continued use.
Use fresh temporary stores when testing intermediate formats.
If intermediate data must remain usable, treat its format as another compatibility baseline.
Do not reuse a version that identifies a compatibility baseline.

Before the first public release, define the supported storage baseline.
Add migrations only for formats that need continued use with newer builds.
Keep strict format and record validation instead of guessing missing fields.
[Store and backup](docs/layout-and-config.md#store-and-backup) defines current compatibility checks and preservation procedures.

## Build, test, and run

Use the SDK in `global.json` and the FAKE build project in `tools/Build`:

```sh
dotnet run --project tools/Build -- --target check
```

| target | scope |
|---|---|
| `build` | Locked restore and solution build |
| `unit` | Build and unit suites |
| `full` | Build, integration, and e2e suites |
| `lint` | Tool restore, formatting check, source boundary checks, locked restore, dependency audit, and F# analyzers |
| `check` | `lint`, `unit`, and `full`; shared dependencies run once |
| `format` | Tool restore and Fantomas formatting of `src`, `tests`, and `tools` |

Use `dotnet run --project tools/Build -- --list` to list all targets.
See [README](README.md#quick-start) for first launch and [commands](docs/layout-and-config.md#commands) for host and client modes.
During an edit loop, build the owning project and run its affected tests:

```sh
dotnet build src/Galatea.App/Galatea.App.fsproj --no-restore -v quiet -m:1
dotnet build tests/Galatea.App.Tests/Galatea.App.Tests.fsproj --no-restore -v quiet -m:1
```

Choose verification for the changed contract:

| change | verification |
|---|---|
| Documentation only | Check local links, anchors, and agreement with owning documents and code. A full application build is unnecessary. |
| Managed code or build configuration | Run affected tests during editing and `check` before handoff. |
| Avatar native code, shaders, or glyph assets | Also run the relevant [avatar build and hardware checks](docs/avatar.md#resources-and-builds). |
| Terminal interaction | Also follow [client acceptance](docs/client-acceptance.md). |

`check` excludes `avatar-glyphs` and `avatar-native`.
[CI](.github/workflows/ci.yml) runs native builds and glyph reproduction separately; platform jobs do not establish hardware or live-provider acceptance.
Report checks that were not run and their effect on acceptance.

Read [Testing](docs/testing.md) when adding tests or changing their runner.
It defines kind labels, parallelism, process ownership, timeouts, logs, and platform fixtures.
Keep independent tests parallel; serialize shared process state and restore it in `finally`.
Use bounded FsCheck properties for Core contracts, preserving shrinking and replay diagnostics.
Keep interruption and recovery scenarios as examples.
Ordinary suites use fake providers; live-provider checks require separate authorization.

## Formatting and CI

- `Directory.Build.props` treats compiler warnings as errors.
- `tools/Build/SourceChecks.fsx` checks catch-all handlers against the reviewed boundary inventory.
  Add handlers only at an owning operation or lifecycle boundary, or to clean up before rethrowing.
  Expected input failures return `Result`; keep the boundary reason and inventory current.
- Application and build dependencies use NuGet Central Package Management and committed `packages.lock.json` files.
  The Build project restores itself in locked mode.
- `.config/dotnet-tools.json` pins Fantomas and the F# analyzer CLI.
  `Directory.Build.targets` selects analyzer-enabled projects and promotes `GRA-STRING-001` and `GRA-STRING-002` to errors.
  After restoring tools and locked packages, run analyzers alone with `dotnet msbuild galatea.slnx -t:AnalyzeFSharpProject -v:quiet -m:1`.

## Secrets and configuration

Follow [credential policy](SECURITY.md#credentials-and-provider-data) and [model configuration](docs/layout-and-config.md#model-providers).
Preserve the [workspace configuration boundary](docs/layout-and-config.md#project-configuration); project files cannot grant provider or tool authority.

Keep development caches and generated workspace copies under `artifacts/`, outside project `.galatea`.
Do not commit application data, authentication files, or a generated store.
