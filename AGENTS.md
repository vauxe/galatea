# Galatea agent guide

Development workflow and coding rules for Galatea. Read [ARCHITECTURE.md](ARCHITECTURE.md) when changing loop semantics, persistence, safety review, scheduling, server API, or layer boundaries, and [README.md](README.md) for CLI and setup contracts.

## Implementation rules

- Parse external input once; model mutually exclusive states with discriminated unions rather than option-heavy records or strings. Match domain DUs exhaustively (avoid `_ ->` catch-alls that hide new cases), return shallow `Result` for expected refusals, and reserve exceptions for bugs and failed I/O.
- Keep `.fsproj` compile order as a one-way layering firewall (pure values and decisions above stateful owners and I/O; avoid `module rec` and mega-`Types.fs` files). Give each mutable state slice, lock, connection, and background resource one owner, and bound all queues and I/O. Prefer function values or small records for DI (reserve classes/interfaces for `IDisposable`/`IAsyncDisposable` owners and .NET interop).
- Keep one authoritative source of truth per contract, catalog, or state slice without shadow DTOs. Use `<Compile Include>` only for per-assembly `internal` helpers in `src/Shared/` and `<ProjectReference>` when sharing CLR type identity across projects. Delete replaced paths and transitional wrappers in the same change.
- Keep NativeAOT paths reflection-free (`Utf8JsonReader`/`Utf8JsonWriter`, no `FSharp.Reflection`), annotate `[<NoEquality; NoComparison>]` on types holding closures or handles, and use `[<Struct>]`, `Span`/`ReadOnlySpan`, or `ResizeArray` on hot loops instead of `seq` state machines or repeated list `@`.
- Naming: `PascalCase` for types, union cases, and public members; `camelCase` for functions, parameters, and locals. Record fields use `camelCase` in `Galatea.Core`, `Galatea.Engine`, `Galatea.Server`, and `Galatea` CLI/`Tui`; use `PascalCase` in `Galatea/Avatar`, `Galatea/Terminal`, and `tools/Build`.
- Repo-specific guards: `Directory.Build.props` sets strict compiler/AOT flags, and metadata tests enforce `Galatea.Sync.withLock` instead of `Operators.lock`/`Monitor`, explicit `StringComparison` on `string.StartsWith`/`EndsWith`, and no P/Invoke to private runtime libraries (`System.Native`). Also keep project references aligned with [ARCHITECTURE.md](ARCHITECTURE.md#9-responsibilities-and-dependencies) and avoid `#nowarn` (scope with `#warnon` if unavoidable).
- Add catch-all handlers only to clean up before rethrowing or at an owning boundary with a colocated `// boundary: <reason>` comment. Preserve stack traces with `reraise ()` (synchronous) or `ExceptionDispatchInfo.Throw` (computation expressions / cross-scope).

## Persistence compatibility

Sessions persist as append-only `history.jsonl`, `board.jsonl`, and atomic `meta.json` under `~/.galatea/sessions/<id>/` (codecs live in `src/Galatea.Engine/Journal.fs`). Keep JSONL event codecs additive or test breaking format changes cleanly against fresh temporary stores; never weaken `O_NOFOLLOW`, `0600`, or writer-only torn-tail recovery invariants.

## Build, test, and verification

Use the SDK in [global.json](global.json) and `tools/Build` (`dotnet run --project tools/Build -- --list` prints all targets; NuGet dependencies use CPM with committed `packages*.lock.json` and pinned Fantomas in `.config/dotnet-tools.json`):

```sh
dotnet run --project tools/Build -- --target quick      # format-check, unit
dotnet run --project tools/Build -- --target check      # format-check, unit, full (offline-safe)
dotnet run --project tools/Build -- --target lint       # format-check, online NuGet audit
dotnet build src/Galatea/Galatea.fsproj --no-restore -v quiet
```

Match verification to the change and report any skipped checks explicitly:

| Change | Verification |
|---|---|
| Documentation only | No build required. |
| Managed code or build config | Affected tests during editing, then `check` before handoff. |
| Terminal interaction or concurrency | Also run `terminal-lifecycle` and `terminal-device`. |
| Native interop, spawn shim, AOT, or Avatar native/assets | Also run `avatar-abi`, `avatar-glyphs`, `publish-aot`, and `aot-smoke` when prerequisites are available. |

`check` excludes `audit` (run `lint` when changing dependencies), `terminal-lifecycle`, `terminal-device`, `avatar-glyphs`, `avatar-native`, `avatar-abi`, `publish-aot`, and `aot-smoke`.

## Documentation and secrets

- Keep [README.md](README.md), [ARCHITECTURE.md](ARCHITECTURE.md), and [AGENTS.md](AGENTS.md) as the authoritative English documents (local root `*.zh-CN.md` mirrors stay untracked via `.gitignore`). Link instead of duplicating rules.
- Project files (`.galatea/agents`, `.galatea/skills`) cannot grant provider or tool authority. Keep caches and generated artifacts under `artifacts/`, outside `.galatea/` directories, and never commit credentials or generated session stores.
