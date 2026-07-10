# Galatea - Agent Guide

This file is for contributor and agent workflow. It is not the design spec.

Read first:

- [ARCHITECTURE.md](ARCHITECTURE.md) - design rationale and invariants.
- [README.md](README.md) - short project overview.
- [docs/README.md](docs/README.md) - longer design notes.

## Working Contract

Keep the architecture in one place: if a rule needs a full explanation, put it in `ARCHITECTURE.md` and link to it here.

Before changing design-sensitive code, preserve these guardrails:

- `decide` and `assemble` stay pure and total.
- The command algebra stays `CallTool`-only; the model step is the loop's cadence (`Decide.due`), never a command. Add external reach as tools behind `CallTool`, not as new commands.
- Inbound input and returned tool content stay content-only; provider protocol parts enter only through validated replies and ledger projection.
- The loop cadence stays model-owned: tool calls continue after join; no tool calls rest. No default step cap, heartbeat, or anti-repeat rule.
- The loop is the single writer for a store. Parallel work goes through `spawn`.
- Genesis identity and seed stay authoritative in SQLite; files outside it are content-addressed data or rebuildable projections.
- The standing frame preserves `FrameFit`; genesis, provider/catalog changes, and edits to resulting pinned entries must refuse before making it unschedulable.
- Inward tools stay built in and un-gateable: memory tools, `recall`, `status`, `find_tool`, `wake`, `skill`, and `spawn`. Mechanical owner-set quotas may refuse work at capacity without hiding tools.
- `ToolAccess` gates explicit external reach only. Bounded `fs_*` tools never expose the store; unconfined `run` and MCP are owner-trusted process reach until OS sandboxing exists.
- Higher-precedence config arrays replace lower-precedence arrays; `ToolAccess` entries remain atomic so later layers can revoke inherited reach.
- Tool boundaries stay honest: missing, refused, timed-out, or throwing tools report refusal; the runtime never fabricates success.
- The build wires no approver, critic, guardrail model, override path, or runtime-side profile setter.
- Runtime code does not encode persona, care, goals, or disposition. Those belong to the model plus seed/profile.

## Code Boundaries

- `src/Galatea.Core`: algebra, ports, `assemble`, `decide`.
- `src/Galatea.Runtime`: loop, store, persistence, serialization.
- `src/Galatea.App`: config, provider adapters, built-in and external tools, MCP mounting, spawn, and process wiring.
- `mcp/`: project-owned MCP servers. They are external adapters, not runtime core.
- `seed/`: runtime seed material, not developer documentation.
- `docs/`: detailed design notes that are not first-read entry points.

Prefer removing a concept to adding machinery. Keep changes close to the layer that owns the behavior.

## Documentation

- Developer docs and code comments are English, neutral, and mechanism-focused.
- Say model, loop, ledger, agent, or runtime. Do not use gendered or anthropomorphic developer prose.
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

`run`/session tests use Unix shell commands and are ignored off Unix. Product shell resolution remains platform-aware.
Full App tests bind loopback fake servers; rerun them outside restricted sandboxes if `TcpListener` reports `SocketException (13)`.

The .NET SDK is pinned by `global.json`; `Directory.Build.props` treats compiler warnings as errors.
NuGet restore uses committed `packages.lock.json`; CI verifies locked restore and audits packages with `dotnet list galatea.slnx package --vulnerable --include-transitive --no-restore`.

Formatting is Fantomas, pinned in `.config/dotnet-tools.json` and configured by `.editorconfig`. Run `dotnet tool restore` once after cloning, then `dotnet fantomas src tests mcp` to format or `dotnet fantomas --check src tests mcp` to verify without writing.

Static analysis is the G-Research F# analyzers, run out-of-band by the `fsharp-analyzers` CLI (also pinned in the tool manifest) — they are not the F# compiler and do not run at build time. The analyzer DLLs come from an analyzers-only `PackageReference` on each production project. Run them with the CLI, pointing `--analyzers-path` at the restored package (`~/.nuget/packages/g-research.fsharp.analyzers/*/analyzers/dotnet/fs`); CI does this in the `lint` job. The `lint` job promotes `GRA-STRING-001`/`GRA-STRING-002` (culture-sensitive `String.StartsWith`/`EndsWith`) to blocking errors via `--treat-as-error`; every other finding stays an advisory warning. The `lint` job also runs the Fantomas check.

Provider API keys are read only from environment variables named by `keyEnv`. The `openai-chatgpt` provider kind is the non-key auth modality; see ARCHITECTURE.md § Provider Dialects. Project-local `galatea.config.json` is ignored by this repo and must never contain raw secrets.
