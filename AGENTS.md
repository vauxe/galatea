# Galatea agent guide

Development workflow for Galatea. See [CONTRIBUTING.md](CONTRIBUTING.md) for commit and PR guidelines.

## Read before changing code

Read [ARCHITECTURE.md](ARCHITECTURE.md) and [Implementation status](docs/status.md) when changing semantics, persistence, scheduling, recovery, or layer boundaries. Otherwise read only the owning document for your area (`.fsproj` files list implementation files in compile order):

| area | owning document |
|---|---|
| CLI, directories, config, limits, backup | [Configuration and operation](docs/configuration.md) |
| Sessions, store, context, loop, permissions, delegation, recovery | [Agent core](docs/agent.md) |
| Model adapters, dialects, operating instruction | [Providers](docs/providers.md) |
| Tools, shell, OS sandbox, MCP, Skills | [Execution](docs/execution.md) |
| Client wire messages and transports | [Client protocol](docs/client.md) |
| Client state, effects, and rendering | [TUI architecture](docs/tui-architecture.md) |
| Terminal interaction and key bindings | [Terminal client](docs/terminal-client.md) |
| Avatar setup, rendering internals, native builds | [Terminal avatar](docs/avatar.md), [Avatar architecture](docs/avatar-architecture.md) |
| Test runner, fixtures, client acceptance | [Testing](docs/testing.md) |

## Implementation rules

- Parse external input once; model mutually exclusive states with discriminated unions rather than option-heavy records or strings. Match domain DUs exhaustively (avoid `_ ->` catch-alls that hide new cases), return shallow `Result` for expected refusals without nested monad stacks or SRTP gymnastics, and reserve exceptions for bugs and failed I/O.
- Keep `.fsproj` file order as a one-way layering firewall (pure values and decisions above stateful owners and I/O; avoid `module rec` and mega-`Types.fs` files). Give mutable state, locks, connections, and background resources one owner each, and bound all queues and I/O. Prefer function values or small records for dependency injection (reserve classes/interfaces for `IDisposable` resources, stateful/locked owners, and .NET interop), keep decisions pure, annotate public module boundaries explicitly, and render views from read-only snapshots.
- Build deep modules and keep one authoritative source of truth per contract, catalog, or state slice without shadow DTOs. Use `<Compile Include>` only for per-assembly `internal` helpers and `<ProjectReference>` when sharing CLR type identity across projects. Keep non-core capabilities confined to their owning boundary and easy to delete; delete replaced paths and transitional wrappers in the same change, and add abstractions, caches, or config only for concrete needs.
- Keep NativeAOT paths reflection-free (`Utf8JsonReader`/`Utf8JsonWriter`, no `FSharp.Reflection`), annotate `[<NoEquality; NoComparison>]` on types holding closures or handles, and use `[<Struct>]`, `Span`/`ReadOnlySpan`, or `ResizeArray` on hot loops instead of `seq` state machines or repeated list `@`.
- Naming: `PascalCase` for types, union cases, and public members; `camelCase` for functions, parameters, and locals. Record fields use `camelCase` in `Galatea.Agent`, `Galatea.Runtime`, `Galatea.App`, `Galatea.Client/Tui`, and new `Galatea.Protocol` records (keep existing wire DTO names); use `PascalCase` in `Galatea.Client/Avatar`, `Galatea.Client/Terminal`, and `tools/Build`.
- Repo-specific guards (enforced by compiler settings in `Directory.Build.props` and test gates): use `Galatea.Sync.withLock` instead of `Operators.lock`/`Monitor`, pass explicit `StringComparison` to `string.StartsWith`/`EndsWith`, do not P/Invoke private runtime libraries (`System.Native`), keep project references aligned with [ARCHITECTURE.md](ARCHITECTURE.md#responsibilities-and-dependencies), and avoid `#nowarn` (scope with `#warnon` if unavoidable).
- Add catch-all handlers only to clean up before rethrowing or at an owning boundary with a colocated `// boundary: <reason>` comment. Preserve stack traces with `reraise ()` (synchronous) or `ExceptionDispatchInfo.Throw` (computation expressions / cross-scope).

## Store compatibility

`galatea.sqlite` tracks its schema with `schemaVersion` in `src/Galatea.Agent/StoreSchema.fs`. Increment `schemaVersion` for incompatible SQL, record, or codec changes, never reassign an existing baseline version, and test breaking changes in fresh temporary stores. See [Store and backup](docs/configuration.md#store-and-backup).

## Build, test, and run

Use the SDK in `global.json` and `tools/Build` (run `dotnet run --project tools/Build -- --list` for all targets; dependencies use NuGet CPM with committed `packages.lock.json` and pinned Fantomas in `.config/dotnet-tools.json`):

```sh
dotnet run --project tools/Build -- --target quick      # doc-check, format-check, unit
dotnet run --project tools/Build -- --target check      # lint, unit, full (integration + e2e)
dotnet build src/Galatea.App/Galatea.App.fsproj --no-restore -v quiet
```

Match verification to the change and report any skipped checks explicitly:

| change | verification |
|---|---|
| Documentation only | `doc-check` only; no build required. |
| Managed code or build config | Affected tests during editing, then `check` before handoff. |
| Terminal interaction or concurrency | Also run `terminal-lifecycle` and `terminal-device`; see [client acceptance](docs/testing.md#client-acceptance). |
| Native interop, ABI, AOT, or Avatar native/assets | Also run `publish-aot`/`aot-smoke` or [avatar checks](docs/avatar-architecture.md#resources-and-builds) when prerequisites are available. |

`check` excludes `terminal-lifecycle`, `terminal-device`, `publish-aot`, `aot-smoke`, `avatar-glyphs`, `avatar-native`, and `live` provider checks. Read [Testing](docs/testing.md) when adding tests or changing the runner.

## Documentation and secrets

- Keep each contract in one owning English document (`README.md` and `docs/` are authoritative; localized READMEs live under `docs/i18n/`, local `*.zh-CN.md` mirrors stay untracked) and link instead of duplicating rules. Record ongoing gaps and qualification limits only in [Implementation status](docs/status.md), without pasting changelogs.
- Follow the [credential policy](SECURITY.md#credentials-and-provider-data) and [workspace boundary](docs/configuration.md#project-configuration): project files cannot grant provider or tool authority. Keep caches and generated copies under `artifacts/`, outside `.galatea` directories, and never commit credentials or generated stores.
