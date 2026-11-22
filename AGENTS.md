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
| CLI, directories, configuration, limits, permissions settings, backup | [Configuration and operation](docs/configuration.md) |
| Sessions, store, ownership, context and compaction, loop, tasks, permission rules, delegation, recovery | [Agent core](docs/agent.md) |
| model adapters, dialects, operating instruction | [Providers](docs/providers.md) |
| tools, shell, Docker Sandbox, MCP, Skills, process and network authority | [Execution](docs/execution.md) |
| client wire messages and transports | [Client protocol](docs/client.md) |
| client state, effects, and rendering | [Client architecture](src/Galatea.App/Tui/README.md) |
| terminal interaction | [Terminal client](docs/terminal-client.md) |
| avatar assets, rendering, lifecycle, and native builds | [Terminal avatar](docs/avatar.md) |
| test organization, runner, process fixtures, and client acceptance | [Testing](docs/testing.md) |
| the gap between design and code | [Implementation status](docs/status.md) |

[Architecture](ARCHITECTURE.md#responsibilities-and-dependencies) owns module boundaries.
The [source maps](README.md#documentation) identify implementation files.

## Implementation rules

- Parse external input once and use typed values internally. Model mutually exclusive states with
  discriminated unions carrying case-specific data. Avoid option-heavy records, string-encoded
  state, and type-erased containers for those states.
- Return `Result` for expected refusals. Use exceptions for bugs and failed I/O.
- Give mutable state and resources one owner each. Bound queues and I/O.
- Keep decisions pure and transaction reads and writes together. Build views from explicit snapshots.
  Keep their closures free of mutable state reads.
- Use small logic modules that depend on earlier definitions in F# compile order. Limit mutual
  recursion to small groups. Use concrete owner types for resource lifetimes.
- Keep one definition per contract and reuse its types in codecs. Avoid shadow DTOs. Add pre-release
  version fields only for a compatibility baseline.
- Require measurements to justify caches and custom parsers. Add public APIs and configuration only
  for a concrete consumer.

## Complete multi-step changes

- Give agreed deliverables and acceptance criteria stable IDs. Read the full inventory when starting
  or resuming work, even after a summary or successful build.
- Track implementation and acceptance separately. Update affected entries with each change and retain
  original criteria. Close only complete, reviewed, tested items after recording the implementation
  location, reviewed revision, and relevant structural, automated, and manual evidence. This applies
  to committed work too.
- Record scope proposals against original requirements with reasons and consequences. Retain every
  deliverable and keep deferred items open. Routine implementation choices stay within existing authorization.
- Before reporting completion, check every original requirement against the final revision, review
  the full diff for regressions, and run required checks on that revision. Report unmet acceptance
  criteria and the actual scope completed.

## Documentation rules

- Give each document one job. README owns first launch and navigation. AGENTS owns development
  workflow, CONTRIBUTING contribution procedure, and SECURITY security policy. Architecture
  explains design choices. Subsystem documents own exact contracts and procedures.
- Write plain, active English with sentence-case headings and one topic per paragraph. Prefer short
  sentences unless a longer one clarifies a cause or trade-off.
- State behavior first. Define project terms on first use. Distinguish digests from summaries.
  Format actual type and field names as code and explain them plainly. Use established terms
  consistently across translations and retain English technical terms when clearer.
- Give each contract one owning document and link to it. Check root summaries and links when it changes.
- Architecture and subsystem design documents define intended behavior. README launch instructions,
  `docs/configuration.md`, `docs/execution.md`, `docs/avatar.md`, and `SECURITY.md` describe running code.
  Record and update implementation and acceptance gaps only in `docs/status.md`.
- Commit English source documents. Optional `*.zh-CN.md` translations stay local and CI omits them.
- Keep entry points and policy at the root and subsystem details in `docs/` or beside the subsystem.
  Reserve `src/Galatea.App/Instructions.md` for bundled runtime instructions.
- Record ADRs only as actual, expensive-to-reverse decisions are made, following an established
  repository convention.

## Store compatibility

- Before changing persisted data, identify the compatibility baseline, the stored format whose data
  must stay usable even for internal use. Increment `schemaVersion` in `src/Galatea.Agent/Store.fs`
  (SQLite `user_version`) for SQL, stored record, or codec changes incompatible with a baseline.
  Keep the version for compatible changes.
- Use one new version per unpublished change while intermediate formats need no continued use. Test
  them in fresh temporary stores. Treat any intermediate format that must stay usable as another
  baseline. Never reassign a baseline's version.
- Define the supported storage baseline before the first public release. Add migrations only for
  formats that must work with newer builds. Validate formats and records strictly. Reject missing
  required fields.
- See [Store and backup](docs/configuration.md#store-and-backup) for compatibility checks and preservation.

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
See [README](README.md#quick-start) for first launch and [commands](docs/configuration.md#commands) for host and client modes.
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
| Terminal interaction | Also follow [client acceptance](docs/testing.md#client-acceptance). |

`check` excludes `avatar-glyphs` and `avatar-native`.
[CI](.github/workflows/ci.yml) runs native builds and glyph reproduction separately; platform jobs do not establish hardware or live-provider acceptance.
Report checks that were not run and their effect on acceptance.

Read [Testing](docs/testing.md) when adding tests or changing their runner.
It defines kind labels, parallelism, process ownership, timeouts, logs, and platform fixtures.
Keep independent tests parallel; serialize shared process state and restore it in `finally`.
Use bounded FsCheck properties for core contracts, preserving shrinking and replay diagnostics.
Keep interruption and recovery scenarios as examples.
Ordinary suites use fake providers; live-provider checks require separate authorization.

## Formatting and CI

- `Directory.Build.props` treats compiler warnings as errors.
- `tools/Build/SourceChecks.fsx` enforces module-boundary dependencies and catch-all handler rules across `src/`.
  Add catch-all handlers only to clean up before rethrowing, or at an owning operation or lifecycle boundary with a colocated `// boundary: <reason>` comment.
  Expected input failures return `Result`.
- Application and build dependencies use NuGet Central Package Management and committed `packages.lock.json` files.
  The Build project restores itself in locked mode.
- `.config/dotnet-tools.json` pins Fantomas and the F# analyzer CLI.
  `Directory.Build.targets` selects analyzer-enabled projects and promotes `GRA-STRING-001` and `GRA-STRING-002` to errors.
  After restoring tools and locked packages, run analyzers alone with `dotnet msbuild galatea.slnx -t:AnalyzeFSharpProject -v:quiet -m:1`.

## Secrets and configuration

Follow [credential policy](SECURITY.md#credentials-and-provider-data) and [model configuration](docs/configuration.md#model-providers).
Preserve the [workspace configuration boundary](docs/configuration.md#project-configuration); project files cannot grant provider or tool authority.

Keep development caches and generated workspace copies under `artifacts/`, outside project `.galatea`.
Do not commit application data, authentication files, or a generated store.
