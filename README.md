# Galatea

Galatea is a self-hosted agent runtime for stateless large language models. It
keeps durable state, builds each model prompt, dispatches tools, records tool and
model outcomes, and surfaces replies through a UI such as the CLI.

In the default runtime, the model remains the only component that chooses what to
say or which tools to call. The runtime supplies continuity, persistence, tool
execution, and honest failure reporting. Prefer precise terms such as
**runtime**, **loop**, **ledger**, **store**, **tool reach**, **tool access**, or
**provider adapter**.

## Read First

- [ARCHITECTURE.md](ARCHITECTURE.md) - design contract, terminology, and
  invariants.
- [docs/README.md](docs/README.md) - focused design notes for memory, layout,
  config, and tool access.
- [AGENTS.md](AGENTS.md) - contributor and coding-agent workflow rules.

## Quick Start

```sh
dotnet build galatea.slnx -v quiet -m:1
dotnet run --project tests/Galatea.Core.Tests --no-build -- --filter-test-list unit
dotnet run --project tests/Galatea.Runtime.Tests --no-build -- --filter-test-list unit
dotnet run --project tests/Galatea.App.Tests --no-build -- --filter-test-list unit
dotnet run --project src/Galatea.App -- --role <role>
dotnet run --project src/Galatea.App -- <store-dir>  # positional explicit store path
```

Without provider config, the app uses the honest stub model adapter. To use a real
provider, copy `galatea.config.example.json` to
`<project>/galatea.config.json` or `~/.config/galatea/config.json`, choose an
active provider profile, set that profile's `kind` to the native wire dialect,
set `keyEnv` to an environment variable name, and set that variable outside the
repo.

Runtime input:

- Type text on stdin.
- Use `@image <path> [caption]` for image input.
- Send Ctrl-D to let the instance rest.

## Architecture At A Glance

```text
person / peer / clock
        |
        v
append-only event ledger -> assemble prompt -> model
        ^                         |
        |                         v
tool results <- CallTool tools <- model reply
```

Core rules:

- **Durable ledger:** every committed event is kept in an append-only event
  ledger.
- **Pure core:** `decide` and `assemble` are pure and total; IO stays in the
  runtime shell.
- **Two commands:** `CallModel` calls the model; `CallTool` runs every tool.
- **Model-owned cadence:** a reply with tool calls continues after the tools
  join; a reply with no tool calls rests.
- **Single writer:** one loop owns one store. Parallel work goes through
  `spawn`, which creates a child instance with its own store.
- **Honest boundary:** missing, refused, timed-out, or throwing tools report
  refusal. The runtime never fabricates success.
- **Deployment policy outside core:** the default build follows the model's
  rest/no-tool-call, refusal, and tool decisions. Approval or override policy
  belongs outside the pure core.

## Current Status

Implemented:

- Core/runtime/app test suites.
- Append-only event ledger, snapshots, blobs, outbox, wakes, and
  model-curated memory files.
- `recall`, `status`, `wake`, `remember`, `revise`, `retire`, and near-overflow
  checkpoint signaling.
- Tools behind `CallTool`: explicit external reach through `run`, `fs_read`, `fs_write`,
  `fs_edit`, and MCP mounts; inward/context/delegation tools through `recall`,
  `status`, `find_tool`, memory tools, configured skill reading, and `spawn`.
- Native provider adapters for OpenAI Chat Completions, Anthropic Messages, and
  OpenAI Responses.

Deferred:

- OS sandbox for `run`.
- Semantic `search` and large-scale recall indexing.
- Authenticated peer bus.
- Rich web / 3D UIs.

## Configuration

Provider keys are read only from environment variables named by `keyEnv`. Never
commit raw secrets. Project-local overrides live at
`<project>/galatea.config.local.json` and are ignored by this repo; XDG config
files must be excluded from any dotfiles or backup repository separately.

OpenAI provider kinds require `contextWindow` because their models endpoint does
not report one. Anthropic can discover the input window. `maxTokens` is an
output cap and can be set manually when discovery is unavailable.

Tool access entries are opt-in. See [docs/tool-access.md](docs/tool-access.md) before
enabling filesystem, shell, or MCP reach.

## Seed And Role

`seed/constitution.md` is the default given. It states only facts about the
runtime and should stay first-person. An owner may provide a richer role seed or
optional `seed/profile.md`; the runtime copies the starting profile once, and the
model revises its runtime profile after that.
