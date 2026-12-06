# Galatea agent guide

This file defines the development workflow for Galatea. See [CONTRIBUTING.md](CONTRIBUTING.md) for pull request and commit guidelines.

## Read before changing code

1. Read [README.md](README.md) for an overview and documentation map.
2. If your change affects semantics, persistence, scheduling, recovery, or layer boundaries, read [ARCHITECTURE.md](ARCHITECTURE.md) and [Implementation status](docs/status.md).
3. Read only the subsystem document that owns the contract you are changing:

| change area | owning document |
|---|---|
| CLI, directories, configuration, limits, permissions settings, backup | [Configuration and operation](docs/configuration.md) |
| Sessions, store, ownership, context and compaction, loop, tasks, permission rules, delegation, recovery | [Agent core](docs/agent.md) |
| Model adapters, dialects, operating instruction | [Providers](docs/providers.md) |
| Tools, shell, OS sandbox, MCP, Skills, process and network authority | [Execution](docs/execution.md) |
| Client wire messages and transports | [Client protocol](docs/client.md) |
| Client state, effects, and rendering | [TUI architecture](docs/tui-architecture.md) |
| Terminal interaction and key bindings | [Terminal client](docs/terminal-client.md) |
| Avatar setup and user controls | [Terminal avatar](docs/avatar.md) |
| Avatar rendering internals, native builds, and diagnostics | [Avatar architecture](docs/avatar-architecture.md) |
| Test organization, runner, fixtures, and client acceptance | [Testing](docs/testing.md) |
| Current gaps, deferred work, and verification boundaries | [Implementation status](docs/status.md) |

[Architecture](ARCHITECTURE.md#responsibilities-and-dependencies) owns module boundaries; the `.fsproj` files list implementation files in compile order.

## Implementation rules

- Parse external input once and use typed values internally. Model mutually exclusive states with discriminated unions carrying case-specific data rather than option-heavy records or string-encoded state.
- Return `Result` for expected refusals. Reserve exceptions for bugs and failed I/O.
- Give mutable state and resources one owner each, and bound all queues and I/O.
- Keep decisions pure, group transactional reads and writes together, and build views from explicit snapshots whose closures do not read mutable state.
- Favor small modules in F# compile order, limit mutual recursion to small groups, and use concrete owner types for resource lifetimes.
- Use `PascalCase` for types, discriminated union cases, and new public type members (especially across assembly or .NET boundaries), and `camelCase` for module-bound functions, parameters, and local values. Match record field casing to the owning subsystem (`camelCase` in `Galatea.Agent`, `Galatea.Runtime`, `Galatea.App`, and `Galatea.Client/Tui`; `PascalCase` in `Galatea.Client/Avatar`, `Galatea.Client/Terminal`, and `tools/Build`). Keep existing `Galatea.Protocol` wire DTO field names for continuity, and use `camelCase` for new Protocol records instead of `snake_case` because codecs map wire keys explicitly.
- Keep one definition per contract and reuse it in codecs without shadow DTOs. Add pre-release version fields only for a defined compatibility baseline.
- Require measurements to justify caches or custom parsers. Add public APIs and configuration only for concrete consumers.

## Multi-step changes

- Before starting a multi-step change, list the agreed deliverables and acceptance criteria and re-check them when resuming work.
- Keep deferred or out-of-scope items explicit, with reasons and consequences, rather than silently dropping them.
- Before reporting completion, check every requirement against the final revision, review the full diff for regressions, and run the required checks. Report any unmet criteria or unrun checks explicitly.
- Record ongoing implementation gaps, deferred work, and qualification limits in [Implementation status](docs/status.md); do not paste commit-by-commit changelogs or temporary acceptance ledgers into committed documentation.

## Documentation rules

- Give each document one job: `README.md` owns first launch and navigation, `AGENTS.md` owns development workflow, `CONTRIBUTING.md` owns contribution procedure, `SECURITY.md` owns security policy, `ARCHITECTURE.md` explains design choices, and subsystem docs own exact contracts.
- Write plain, active English with sentence-case headings, short sentences, and one topic per paragraph.
- State behavior first, define project terms on first use, and distinguish content digests (byte hashes) from prose summaries. Format actual type and field names as code.
- Give each contract one owning document and link to it instead of duplicating rules. Check root summaries and links when a contract changes.
- Keep `README.md`, `docs/configuration.md`, `docs/execution.md`, `docs/avatar.md`, and `SECURITY.md` aligned with running code. Record gaps and qualification boundaries only in `docs/status.md`.
- Commit English source documents and localized README files under `docs/i18n/` (`README.md` and `docs/` remain authoritative). Optional root `*.zh-CN.md` mirrors stay local and CI ignores them.
- Keep entry points and policy at the repository root and subsystem documentation in `docs/`. Reserve `src/Galatea.Runtime/Instructions.md` for bundled runtime instructions and `src/Galatea.Runtime/Guide.md` for the bundled offline guide.
- Add ADRs only for expensive-to-reverse decisions once a repository ADR convention is established.

## Store compatibility

- Before changing persisted data, identify any compatibility baseline whose stored data must remain readable. For incompatible SQL, record, or codec changes, increment the affected store's version. Keep the version unchanged for compatible edits.
- The unified store uses `schemaVersion` in `src/Galatea.Agent/StoreSchema.fs` for SQLite `user_version` on `galatea.sqlite`.
- Use one new version per unpublished breaking change while intermediate formats need no continued use, and test in fresh temporary stores. Never reassign a baseline's version.
- Define the supported storage baseline before the first public release. Add migrations only for formats that must stay compatible, validate stored records strictly, and reject missing required fields.
- See [Store and backup](docs/configuration.md#store-and-backup) for compatibility checks and backup procedures.

## Build, test, and run

Use the SDK in `global.json` and the build project in `tools/Build`:

```sh
dotnet run --project tools/Build -- --target check
```

| target | scope |
|---|---|
| `build` | Locked restore and solution build |
| `unit` | Build and unit suites |
| `full` | Build, integration, and e2e suites |
| `lint` | Tool restore, formatting check, doc link checks, locked restore, and dependency audit |
| `quick` | Local lint checks (`doc-check`, `format-check`) and `unit` suites (skips online `audit` and `full`) |
| `check` | `lint`, `unit`, and `full` (shared dependencies run once) |
| `install` | Locked restore, Release publish of `Galatea.App`, and local install to `~/.local/bin/galatea` |
| `format` | Tool restore and Fantomas formatting of `src`, `tests`, and `tools` |

Run `dotnet run --project tools/Build -- --list` to see all targets. See [README](README.md#quick-start) for first launch and [commands](docs/configuration.md#commands) for host and client modes.

During an edit loop, build the owning project and run affected tests directly:

```sh
dotnet build src/Galatea.App/Galatea.App.fsproj --no-restore -v quiet
dotnet build tests/Galatea.App.Tests/Galatea.App.Tests.fsproj --no-restore -v quiet
```

Match verification to the changed area:

| change | verification |
|---|---|
| Documentation only | Run `dotnet run --project tools/Build -- --target doc-check` and check agreement with owning documents and code. A full build is unnecessary. |
| Managed code or build configuration | Run affected tests during editing and `check` before handoff. |
| Avatar native code, shaders, or glyph assets | Also run the relevant [avatar build and hardware checks](docs/avatar-architecture.md#resources-and-builds). |
| Terminal interaction | Also follow [client acceptance](docs/testing.md#client-acceptance). |

`check` excludes `avatar-glyphs`, `avatar-native`, and `live` provider checks. [CI](.github/workflows/ci.yml) runs native builds and glyph reproduction separately; platform CI jobs do not establish hardware GPU or live-provider acceptance. Report any skipped checks and their impact on acceptance.

Read [Testing](docs/testing.md) when adding tests or changing the runner. It owns kind labels, parallelism, process ownership, FsCheck property guidelines, timeouts, and platform fixtures.

## Formatting and CI

- `Directory.Build.props` sets `<WarningLevel>5</WarningLevel>`, treats compiler warnings as errors, enables `<Nullable>enable</Nullable>`, `<ReflectionFree>true</ReflectionFree>`, and `<RealSig>true</RealSig>`, and opts into selected compiler warnings via `<WarnOn>`. Library projects (`Galatea.Protocol`, `Galatea.Agent`, `Galatea.Runtime`, and `Galatea.Client`) enable `<IsAotCompatible>true</IsAotCompatible>`. Scope any required `#nowarn` with a matching `#warnon`.
- Keep project references aligned with the [dependency graph](ARCHITECTURE.md#responsibilities-and-dependencies) (enforced by build tests and the `TerminalIsolationGate` test). Use `System.Threading.Lock` via `Galatea.Sync.withLock` for in-process mutual exclusion instead of `Operators.lock` or `System.Threading.Monitor`, and do not P/Invoke private runtime libraries such as `System.Native` (enforced by the assembly IL gates). Use explicit `StringComparison` with `string.StartsWith` and `string.EndsWith` (single-`char` and span overloads are unaffected). Add catch-all handlers only to clean up before rethrowing, or at an owning operation or lifecycle boundary with a colocated `// boundary: <reason>` comment. Preserve original stack traces when rethrowing: use `reraise ()` in synchronous handlers, and `ExceptionDispatchInfo.Throw` in computation expressions or cross-scope rethrows.
- Application and build dependencies use NuGet Central Package Management with committed `packages.lock.json` files. The Build project restores itself in locked mode.
- `.config/dotnet-tools.json` pins Fantomas.

## Secrets and configuration

Follow the [credential policy](SECURITY.md#credentials-and-provider-data) and [model configuration](docs/configuration.md#model-providers). Preserve the [workspace configuration boundary](docs/configuration.md#project-configuration): project files cannot grant provider or tool authority.

Keep development caches and generated workspace copies under `artifacts/`, outside project `.galatea` directories. Never commit application data, authentication files, or generated stores.
