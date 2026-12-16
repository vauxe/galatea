# Galatea agent guide

Development workflow and coding rules for Galatea. Read [ARCHITECTURE.md](ARCHITECTURE.md) when changing loop semantics, persistence, safety review, scheduling, server API, or layer boundaries, and [README.md](README.md) for CLI and setup contracts.

## Implementation rules

- **Domain modeling**: parse external input once; model mutually exclusive states with discriminated unions rather than option-heavy records or strings. Match domain DUs exhaustively (avoid `_ ->` catch-alls that hide new cases), return shallow `Result` for expected refusals, and reserve exceptions for bugs and failed I/O.
- **Layering & ownership**: keep `.fsproj` compile order as a one-way firewall (pure logic above stateful owners and I/O; avoid `module rec` and mega-`Types.fs`), aligned with [ARCHITECTURE.md](ARCHITECTURE.md#2-project-layout-and-dependencies). Give each mutable state slice, lock, connection, and background resource one owner, and bound all queues and I/O. Prefer functions or small records for DI; reserve classes/interfaces for `IDisposable`/`IAsyncDisposable` owners and .NET interop.
- **Single source of truth**: avoid shadow DTOs and delete replaced paths or wrappers in the same change. Use `<ProjectReference>` when sharing CLR type identity across projects; restrict cross-project `<Compile Include>` to per-assembly `internal` helpers in `src/Shared/` (excluding standalone build tooling in `tools/Build`).
- **NativeAOT & hot paths**: keep runtime paths reflection-free (`Utf8JsonReader`/`Utf8JsonWriter`, no `FSharp.Reflection`), annotate `[<NoEquality; NoComparison>]` on types holding closures or handles, and use `[<Struct>]`, `Span`/`ReadOnlySpan`, or `ResizeArray` on hot loops instead of `seq` state machines or repeated list `@`.
- **Naming**: `PascalCase` for types, union cases, and public members; `camelCase` for functions, parameters, and locals. Record fields use `camelCase` in `Galatea.Core`, `Galatea.Engine`, `Galatea.Server`, and `Galatea` CLI/`Tui`, and `PascalCase` in `Galatea/Avatar`, `Galatea/Terminal`, and `tools/Build` (bridge records interfacing directly with `Terminal`/`Avatar` may keep `PascalCase`).
- **Repo-specific gates**: `Directory.Build.props` enforces strict compiler/AOT flags, and unit metadata gates enforce `Galatea.Sync.withLock` (no `Operators.lock`/`Monitor`), explicit `StringComparison` on `string.StartsWith`/`EndsWith`, and no P/Invoke to private runtime libraries (`System.Native`). Avoid `#nowarn` (pair with `#warnon` if unavoidable).
- **Error boundaries**: add catch-all handlers only to clean up before rethrowing or at an owning boundary with a colocated `// boundary: <reason>` comment. Preserve stack traces with `reraise ()` (synchronous) or `ExceptionDispatchInfo.Throw` (computation expressions / cross-scope).

## Persistence compatibility

Keep JSONL event codecs in `src/Galatea.Engine/Journal.fs` additive (or test breaking format changes cleanly against fresh temporary stores), and never weaken the storage and crash-recovery invariants in [ARCHITECTURE.md](ARCHITECTURE.md#4-storage-and-crash-recovery).

## Build, test, and verification

Use the SDK in [global.json](global.json) and `tools/Build` (`dotnet run --project tools/Build -- --list` prints all targets and dependencies; NuGet uses CPM with committed `packages*.lock.json` and pinned Fantomas in `.config/dotnet-tools.json`):

```sh
dotnet run --project tools/Build -- --target quick      # format-check, unit
dotnet run --project tools/Build -- --target check      # format-check, test (unit/integration/e2e; offline-safe)
dotnet run --project tools/Build -- --target lint       # format-check, online NuGet audit
dotnet build src/Galatea/Galatea.fsproj --no-restore -v quiet
```

Match verification to the change and report any skipped checks explicitly:

| Change | Verification |
|---|---|
| Documentation only | No build required. |
| Managed code or build config | Affected tests during editing, then `check` before handoff. |
| Dependencies (`Directory.Packages.props` / lock files) | Also run `lint` (online NuGet audit). |
| Terminal interaction or concurrency | Also run `terminal-lifecycle` and `terminal-device`. |
| Native interop, spawn shim, AOT, or Avatar native/assets | Also run `avatar-abi`, `avatar-glyphs`, `publish-aot`, and `aot-smoke` when prerequisites are available. |

## Documentation and secrets

- Keep [README.md](README.md), [ARCHITECTURE.md](ARCHITECTURE.md), and [AGENTS.md](AGENTS.md) as the authoritative English documents (local root `*.zh-CN.md` mirrors stay untracked via `.gitignore`). Link instead of duplicating rules.
- Keep caches and generated artifacts under `artifacts/` (outside `.galatea/` directories), and never commit credentials or generated session stores.
