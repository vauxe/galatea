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
| Docker Sandbox shell | [Durable shell](docs/shell.md) |
| child Sessions and briefs | [Delegation](docs/subagents.md) |
| client wire messages and transports | [Client protocol](docs/client.md) |
| client state, effects, and rendering | [Client architecture](docs/client-architecture.md) |
| terminal interaction | [Terminal client](docs/terminal-client.md) |
| avatar assets, rendering, lifecycle, and native builds | [Terminal avatar](docs/avatar.md) |
| client regression tests and terminal acceptance | [Client testing and acceptance](docs/client-acceptance.md) |
| the gap between design and code | [Implementation status](docs/status.md) |
| task evaluation and strategy comparisons | [Evaluation](docs/evaluation.md) |
| process, network, and deployment authority | [Process and network boundary](docs/sandbox.md) |

[Architecture](ARCHITECTURE.md#responsibilities-and-dependencies) owns module boundaries.
The [source maps](README.md#documentation) identify implementation files.

## Documentation rules

- Give each document one primary job.
  README owns first launch and navigation; AGENTS owns development workflow; CONTRIBUTING owns contribution procedure; SECURITY owns security policy.
  Architecture explains design choices. Subsystem documents own exact contracts and procedures.
- Apply the writing rules in [ASD-STE100 Issue 9](https://www.asd-ste100.org/assets/files/ASD-STE100_ISSUE9.pdf).
  Limit procedural sentences to 20 words and descriptive sentences to 25 words.
  Give one instruction per sentence. Put a necessary condition before the instruction.
  Use active voice and complete sentences.
  Keep each paragraph on one topic, with no more than six sentences.
- Use established technical terms consistently.
  Preserve technical detail when dividing long sentences.
  Before claiming full STE compliance, check general words for their approved meaning and part of speech.
  Sentence-length checks alone do not establish compliance.
  Chinese translations use the same clarity principles, with natural Chinese grammar.
- State what happens before explaining why.
  Explain technical details where readers need them. Use sentence-case English headings.
- Define a project-specific term when it first appears.
  Keep real type and field names in code style. Explain their meaning in ordinary language.
  In Chinese translations, retain English terms when they are clearer than a literal translation.
  Distinguish hashes from text summaries.
- Use a single source of truth for each contract; link to its owning document.
  When changing a contract, check its root-document summaries and links for stale statements.
- Architecture and the subsystem design documents define intended behavior.
  These include Context and memory, Provider boundary, Tool interface, Delegation, and Evaluation.
  Client protocol, Client architecture, Terminal client, and Client testing and acceptance also define intended behavior.
- Operational documents describe the running code.
  These include the README quick start, Layout and configuration, Common operations, Durable shell, Process and network boundary, Terminal avatar, and Security.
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
| `lint` | Tool restore, formatting check, locked restore, dependency audit, and F# analyzers |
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

| test kind | scope |
|---|---|
| `unit` | fast and CI-suitable; App tests may use temporary files, environment variables, and local process state |
| `integration` | real filesystem, process, or local HTTP behavior |
| `e2e` | fully wired Runtime with a scripted or fake model adapter |
| `live` | separately authorized real-provider checks; none belong to the ordinary suite |

Keep test projects in the solution's `tests/` folder; the build discovers them through `galatea.slnx`.
Every test must have exactly one kind in its ancestor list labels: `unit`, `integration`, `e2e`, or `live`.
Use a dedicated kind label or a slash- or dot-separated label such as `workspace/integration`.
The shared runner rejects missing kinds, conflicting kinds, empty suites, and focused tests before discovery or execution.

Test projects run one at a time, with four Expecto workers per project.
The shared runner executes synchronous test bodies on dedicated threads.
Their waits must leave shared thread-pool workers available for application continuations.

Keep independent tests parallel.
Use `testSequenced` for tests that change process-wide state read by other tests, including inherited environment variables.
Use `testSequencedGroup` when only tests sharing a named resource need serialization.
Restore changed state in `finally` blocks.

Pass `--sequenced` to a test executable when investigating concurrency failures.
Pass `--parallel-workers N` to override its worker count.
Build targets read validated kinds through `--list-test-kinds` once and skip project-kind pairs without tests.
Each test run prints counts and elapsed time.

Build targets save per-test timings and results to `artifacts/test-results/<project>-<kind>.xml`.
They stream stdout and stderr into `<project>-<kind>.log`, including partial lines.
Failed runs print their captured output and log path.
Discovery has a 30-second deadline; each suite has a 10-minute deadline.

Each command runs under a dedicated process owner.
Command exit or timeout stops owned descendants and retains the existing log.
Linux uses the [existing process owner](docs/sandbox.md#host-side-adapters), including its kernel and procfs requirements.
Windows uses a Job Object; macOS uses an isolated process group.
On macOS, fixtures must not create another session or leave that group.

Git setup fixtures use `tests/GitFixture.fs`.
The helper isolates inherited Git environment variables and system and global configuration without changing the parent process.
Repository configuration remains available for explicit test cases.

Use property-based testing for Core contracts with FsCheck and Expecto.
Bound case counts and generated input sizes.
Preserve shrinking and failure replay diagnostics.
Keep specific interruption and recovery cases as example tests.

Tests for Unix behavior are skipped elsewhere; shell resolution remains platform-aware.
Full App tests bind loopback fake servers.
If sandbox restrictions cause `TcpListener` to report `SocketException (13)`, rerun those tests with the required permissions.
Optional tools under ignored `eval/` are outside the solution and CI.

## Formatting and CI

- `Directory.Build.props` treats compiler warnings as errors.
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
