# Galatea - Agent Guide

This file is for contributor and agent workflow. It is not the design spec.

Read first:

- [ARCHITECTURE.md](ARCHITECTURE.md) - design rationale and invariants.
- [README.md](README.md) - short project overview.
- [docs/README.md](docs/README.md) - longer design notes.

## Working Contract

Architecture lives in one place. Before changing design-sensitive code —
`decide`/`due`/`assemble`, the store, admission, dispatch, tool effects,
authority, or recovery — read the numbered invariants in
[ARCHITECTURE.md](ARCHITECTURE.md#invariants) and preserve them. Do not
restate invariants here or in other docs: if a change needs a new rule, add it
to ARCHITECTURE.md and reference its number. Mechanics and tunable limits
belong to the note under `docs/` that owns the subsystem; implementation
status belongs to [README.md](README.md#current-status).

Non-goals are also binding: keep everything listed in
[ARCHITECTURE.md § Non-Goals and Honest Limits](ARCHITECTURE.md#non-goals-and-honest-limits)
out of the runtime Core; that list is owned there, not restated here.

## Code Boundaries

- `src/Galatea.Core`: semantic algebra, pure projection, `assemble`, `decide`, and `due`.
- `src/Galatea.Runtime`: single-writer loop, instance store, operational attempts, persistence, and serialization.
- `src/Galatea.App`: owner config, ingress/provider/effect adapters, built-in tools, MCP mounting, spawn, and process wiring.
- `mcp/`: project-owned MCP servers. They are external adapters, not runtime core.
- `seed/`: runtime seed material, not developer documentation.
- `docs/`: detailed design notes that are not first-read entry points.

Prefer removing a concept to adding machinery. Keep changes close to the layer that owns the behavior.

## Documentation

- Developer docs and code comments are English, neutral, and mechanism-focused.
- Use the terms defined in [ARCHITECTURE.md § Terms](ARCHITECTURE.md#terms);
  do not invent synonyms for them, and do not use gendered or anthropomorphic
  developer prose.
- `seed/constitution.md` is repository seed material: it may use first-person
  agent text, but it is not an implicit runtime default.
- Keep root docs for entry points and policy; put secondary design notes under `docs/`; keep subsystem docs beside the subsystem.

## Build, Test, Run

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build galatea.slnx --no-restore -v quiet
dotnet run --project tests/Galatea.Core.Tests --no-build
dotnet run --project tests/Galatea.Runtime.Tests --no-build
dotnet run --project tests/Galatea.App.Tests --no-build
dotnet run --project tests/Galatea.Core.Tests --no-build -- --filter-test-list unit
dotnet run --project tests/Galatea.Runtime.Tests --no-build -- --filter-test-list unit
dotnet run --project tests/Galatea.App.Tests --no-build -- --filter-test-list unit
dotnet run --project src/Galatea.App -- --role <role>
dotnet run --project src/Galatea.App -- --role <role> --store <store-dir>
```

Test kinds:

- `unit`: fast and CI-suitable; App unit tests may use temp files, env vars, and local process state.
- `integration`: real filesystem/process/local HTTP.
- `e2e`: whole wired runtime with scripted or fake model adapter.
- `live`: ignored unless explicitly enabled, and spends real provider usage. Use `GALATEA_E2E_LLM=1` + `GALATEA_E2E_CONFIG=<abs path>` for provider tests, and `GALATEA_E2E_AGENTS=1` for Claude/Codex MCP tools.

`run`/session tests use Unix shell commands and are ignored off Unix. Shell resolution remains platform-aware.
Full App tests bind loopback fake servers; rerun them outside restricted sandboxes if `TcpListener` reports `SocketException (13)`.

The .NET SDK is pinned by `global.json`; `Directory.Build.props` treats compiler warnings as errors.
NuGet restore uses committed `packages.lock.json`; CI verifies locked restore and audits packages with `dotnet list galatea.slnx package --vulnerable --include-transitive --no-restore`.

Formatting is Fantomas, pinned in `.config/dotnet-tools.json` and configured by `.editorconfig`. Run `dotnet tool restore` once after cloning, then `dotnet fantomas src tests mcp` to format or `dotnet fantomas --check src tests mcp` to verify without writing.

Static analysis is the G-Research F# analyzers, run out-of-band by the `fsharp-analyzers` CLI (also pinned in the tool manifest) — they are not the F# compiler and do not run at build time. The analyzer DLLs come from an analyzers-only `PackageReference` on each production project. Run them with the CLI, pointing `--analyzers-path` at the restored package (`~/.nuget/packages/g-research.fsharp.analyzers/*/analyzers/dotnet/fs`); CI does this in the `lint` job. The `lint` job promotes `GRA-STRING-001`/`GRA-STRING-002` (culture-sensitive `String.StartsWith`/`EndsWith`) to blocking errors via `--treat-as-error`; every other finding stays an advisory warning. The `lint` job also runs the Fantomas check.

Provider API keys are read only from environment variables named by `keyEnv`.
The `openai-chatgpt` and `openai-chatgpt-lite` provider kinds are the non-key auth modality; see
[Provider Authority](docs/layout-and-config.md#provider-authority). Project-local
config is never loaded implicitly; if selected explicitly with `--config`, it
must still contain only secret names, never raw secrets.
